import {TerrainCompositor} from './playback-terrain-gpu.mjs';
import {drawTerrainFrame} from './playback-terrain-frame.mjs';
import {terrainIndex} from './playback-terrain-index.mjs';
import {contourIntervalForScale, contourStyle, drawContourLabels} from './playback-topography.mjs';

const geometryLayers = new Set(['roads','contours','powerlines','buildings','walls']);

export class ResidentTerrain {
  constructor(canvas, changed, failed) {
    this.changed = changed;
    this.failed = failed;
    this.compositor = new TerrainCompositor(canvas, changed, true, true);
    const gl = this.gl = this.compositor.gl;
    const shader = (type, source) => {
      const result = gl.createShader(type);
      gl.shaderSource(result, source);
      gl.compileShader(result);
      if (!gl.getShaderParameter(result, gl.COMPILE_STATUS)) throw new Error(gl.getShaderInfoLog(result));
      return result;
    };
    const vertex = shader(gl.VERTEX_SHADER, `#version 300 es
      in vec2 world; in vec2 offset; in vec3 tint; in float order;
      uniform vec2 center; uniform vec2 viewport; uniform float scale; uniform float weight;
      out vec3 color;
      void main() {
        vec2 p = (world-center)*scale + offset*(weight/8192.0);
        gl_Position = vec4(p*2.0/viewport, order, 1.0);
        color = tint;
      }`);
    const fragment = shader(gl.FRAGMENT_SHADER, `#version 300 es
      precision highp float; in vec3 color; uniform float opacity; out vec4 pixel;
      void main() { pixel = vec4(color*opacity,opacity); }`);
    const program = this.program = gl.createProgram();
    gl.attachShader(program,vertex);
    gl.attachShader(program,fragment);
    gl.linkProgram(program);
    gl.deleteShader(vertex);
    gl.deleteShader(fragment);
    if (!gl.getProgramParameter(program,gl.LINK_STATUS)) throw new Error(gl.getProgramInfoLog(program));
    this.uniforms = Object.fromEntries(['center','viewport','scale','weight','opacity'].map(key => [key,gl.getUniformLocation(program,key)]));
    this.vao = gl.createVertexArray();
    gl.bindVertexArray(this.vao);
    this.buffer = gl.createBuffer();
    gl.bindBuffer(gl.ARRAY_BUFFER,this.buffer);
    for (const [name,size,type,normalized,offset] of [
      ['world',2,gl.FLOAT,false,0],['offset',2,gl.SHORT,false,8],
      ['tint',3,gl.UNSIGNED_BYTE,true,12],['order',1,gl.FLOAT,false,16],
    ]) {
      const location = gl.getAttribLocation(program,name);
      gl.enableVertexAttribArray(location);
      gl.vertexAttribPointer(location,size,type,normalized,20,offset);
    }
  }

  reset() {
    this.worker?.terminate();
    this.worker = null;
    this.source = this.extra = this.query = this.contourQuery = this.labels = null;
    this.hasRoads = this.hasContours = this.hasPowerLines = false;
    this.key = null;
    const gl = this.gl;
    gl.bindBuffer(gl.ARRAY_BUFFER,this.buffer);
    gl.bufferData(gl.ARRAY_BUFFER,0,gl.STATIC_DRAW);
  }

  dispose() {
    this.worker?.terminate();
    this.worker = null;
    this.gl.getExtension('WEBGL_lose_context')?.loseContext();
  }

  setGeometry(source, extra) {
    if (this.source === source && this.extra === extra) return;
    this.worker?.terminate();
    this.worker = null;
    this.source = source;
    this.extra = extra;
    this.query = this.contourQuery = this.labels = null;
    this.hasRoads = this.hasContours = this.hasPowerLines = false;
    this.key = null;
    const features = source?.features.filter(feature => geometryLayers.has(feature.layer)) ?? [];
    if (!features.length && !extra?.length) return;
    const layers = new Set(features.map(feature => feature.layer));
    const worker = new Worker(new URL('./playback-terrain-resident-worker.mjs',import.meta.url),{type:'module'});
    this.worker = worker;
    const fail = error => { if (this.worker === worker) this.failed(error); };
    worker.onerror = event => fail(event.message);
    worker.onmessage = ({data}) => {
      if (this.worker !== worker) return;
      if (data.error) { fail(data.error); return; }
      try {
        const gl = this.gl;
        gl.bindBuffer(gl.ARRAY_BUFFER,this.buffer);
        gl.bufferData(gl.ARRAY_BUFFER,new Uint8Array(data.buffer),gl.STATIC_DRAW);
        if (gl.getError() !== gl.NO_ERROR) throw new Error('GPU terrain buffer upload failed');
        this.query = terrainIndex(data.ranges.filter(range => range.layer !== "contours"),128);
        this.contourQuery = terrainIndex(data.ranges.filter(range => range.layer === "contours"), 128);
        this.hasRoads = data.ranges.some(range => range.layer === 'roads');
        this.hasContours = data.ranges.some(range => range.layer === 'contours');
        this.hasPowerLines = data.ranges.some(range => range.layer === 'powerlines');
        this.labels = data.labels;
        this.key = null;
        this.worker = null;
        worker.terminate();
        this.changed();
      } catch (error) { fail(error); }
    };
    worker.postMessage({version:1,features:[...features,...(extra ?? []).filter(feature => !layers.has(feature.layer))]});
  }

  paint(bounds, images, options, view, width, height, dpr, exact) {
    if (this.compositor.lost) throw new Error('GPU terrain context lost');
    const sources = Object.values(images);
    if (sources.some(image => image && Math.max(image.naturalWidth ?? image.width,image.naturalHeight ?? image.height) > this.compositor.maxTextureSize))
      throw new Error('Terrain texture exceeds the GPU limit');
    const key = JSON.stringify([view.x,view.z,view.scale,width,height,dpr,options]);
    if (!exact && key === this.key && sources.length === this.sources?.length && sources.every((source,i)=>source === this.sources[i])) return;
    this.key = key;
    this.sources = sources;
    const render = this.compositor;
    const textures = [images.roads, images.powerHigh, images.powerMedium, images.powerLow,
      images.contours, images.contours5, images.contours10, images.contours20];
    if (!render.begin(width,height,dpr,new Set(textures))) return;
    const textureRevision = render.textureRevision;
    const dx = (width/2+3)/view.scale, dz = (height/2+3)/view.scale;
    const extent = [view.x-dx,view.z-dz,view.x+dx,view.z+dz];
    const visible = this.query?.(extent) ?? [];
    const textured = Boolean(options.terrainRelief && images.relief && images.ocean);
    this.labelStyle = options.terrainContours && this.hasContours ? contourStyle(view.scale,textured) : null;
    drawTerrainFrame(render,bounds,images,options,view,width,height,null,null,{
      separateGround:true,
      roads:this.hasRoads,
      powerLines:this.hasPowerLines ? () => {
        this.draw(visible.filter(range => range.layer === 'powerlines'),view,width,height,1,1);
        render.resume();
      } : null,
      contours:this.hasContours ? () => this.drawContours(this.contourQuery(extent), view, width, height, textured) : null,
      structures:() => this.draw(visible.filter(range => {
        if (range.layer === 'roads') return options.terrainRoads;
        return (range.layer === 'buildings' || range.layer === 'walls') && options.terrainBuildings;
      }),view,width,height,1,1),
    });
    if (render.textureRevision !== textureRevision && this.gl.getError() !== this.gl.NO_ERROR)
      throw new Error('GPU terrain texture upload failed');
  }

  drawContours(visible, view, width, height, textured) {
    const interval = contourIntervalForScale(view.scale);
    const contours = visible.filter(r => r.layer === 'contours' && r.kind !== 0 && r.kind % interval === 0);
    const index = interval * 5;
    const style = contourStyle(view.scale, textured);
    this.draw(contours.filter(r => r.kind % index !== 0), view, width, height, style.minorWidth, style.minorOpacity);
    this.draw(contours.filter(r => r.kind % index === 0), view, width, height, style.indexWidth, style.indexOpacity);
    this.compositor.resume();
  }

  paintLabels(ctx,view,width,height) {
    if (!this.labelStyle?.labels) return;
    drawContourLabels(ctx,[],view,width,height,5,this.labelStyle,this.labels);
  }

  draw(ranges,view,width,height,weight,opacity) {
    if (!ranges.length) return;
    const gl = this.gl;
    gl.enable(gl.DEPTH_TEST);
    gl.depthFunc(opacity < 1 ? gl.LESS : gl.LEQUAL);
    gl.clear(gl.DEPTH_BUFFER_BIT);
    gl.useProgram(this.program);
    gl.bindVertexArray(this.vao);
    gl.uniform2f(this.uniforms.center,view.x,view.z);
    gl.uniform2f(this.uniforms.viewport,width,height);
    gl.uniform1f(this.uniforms.scale,view.scale);
    gl.uniform1f(this.uniforms.weight,weight);
    gl.uniform1f(this.uniforms.opacity,opacity);
    let first = 0, count = 0;
    for (const range of ranges) {
      if (!range.count) continue;
      if (count && first+count !== range.first) { gl.drawArrays(gl.TRIANGLES,first,count); count = 0; }
      if (!count) first = range.first;
      count += range.count;
    }
    if (count) gl.drawArrays(gl.TRIANGLES,first,count);
  }
}
