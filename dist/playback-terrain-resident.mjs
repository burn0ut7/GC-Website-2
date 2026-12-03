import {TerrainCompositor} from './playback-terrain-gpu.mjs';
import {drawTerrainFrame} from './playback-terrain-frame.mjs';
import {terrainIndex} from './playback-terrain-index.mjs';
import {contourIntervalForScale, contourStyle, drawContourLabels} from './playback-topography.mjs';

const geometryLayers = new Set(['roads','contours','powerlines','buildings','walls']);

export class ResidentTerrain {
  constructor(canvas, changed, failed) {
    this.changed = changed;
    this.failed = failed;
    this.compositor = new TerrainCompositor(canvas, changed, false, true);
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
    this.source = this.extra = this.query = this.labels = null;
    this.hasRoads = this.hasPower = this.hasContours = false;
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
    this.query = this.labels = null;
    this.hasRoads = this.hasPower = this.hasContours = false;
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
        this.query = terrainIndex(data.ranges,512);
        this.hasRoads = data.ranges.some(range => range.layer === 'roads');
        this.hasPower = data.ranges.some(range => range.layer === 'powerlines');
        this.hasContours = data.ranges.some(range => range.layer === 'contours');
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
    if (!render.begin(width,height,dpr,new Set(sources))) return;
    const textureRevision = render.textureRevision;
    const dx = (width/2+3)/view.scale, dz = (height/2+3)/view.scale;
    const visible = this.query?.([view.x-dx,view.z-dz,view.x+dx,view.z+dz]) ?? [];
    const power = this.hasPower && (this.hasRoads || !options.terrainRoads || !images.roads);
    this.labelStyle = options.terrainContours && this.hasContours ? contourStyle(view.scale,Boolean(options.terrainRelief && images.relief && images.ocean)) : null;
    drawTerrainFrame(render,bounds,images,options,view,width,height,null,null,{
      roads:this.hasRoads,
      power,
      contours:this.hasContours ? textured => {
        const style = this.labelStyle;
        if (!style.visible) return;
        const interval = contourIntervalForScale(view.scale);
        const fade = textured ? Math.max(0,Math.min(1,(view.scale-.45)/1.15)) : 1;
        const lines = visible.filter(range => range.layer === 'contours' && range.kind % interval === 0);
        const alpha = fade*fade*(3-2*fade);
        this.draw(lines.filter(range => range.kind % (interval*5) !== 0),view,width,height,.8,alpha*(textured?.42:.65));
        this.draw(lines.filter(range => range.kind % (interval*5) === 0),view,width,height,1.35,alpha*(textured?.74:.90));
        render.resume();
      } : null,
      structures:() => this.draw(visible.filter(range => {
        if (range.layer === 'roads') return options.terrainRoads;
        if (range.layer === 'buildings') return options.terrainBuildings;
        if (range.layer === 'walls') return options.terrainBuildings && view.scale >= .4;
        return range.layer === 'powerlines' && power && options.terrainPower && view.scale >= ([.0625,.125,.25][range.kind] ?? 0);
      }),view,width,height,1,1),
    });
    if (render.textureRevision !== textureRevision && this.gl.getError() !== this.gl.NO_ERROR)
      throw new Error('GPU terrain texture upload failed');
  }

  paintLabels(ctx,view,width,height) {
    if (!this.labelStyle?.labels) return;
    const interval = contourIntervalForScale(view.scale);
    drawContourLabels(ctx,[],view,width,height,interval,this.labelStyle,this.labels[interval]);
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
