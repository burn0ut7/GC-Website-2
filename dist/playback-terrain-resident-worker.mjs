import {buildTerrainMesh} from './playback-terrain-mesh.mjs';
import {contourLabelLayout} from './playback-topography.mjs';

self.onmessage = ({data}) => {
  try {
    const {batches, bytes} = buildTerrainMesh(data, true);
    if (bytes / 32 * 20 > 192 * 1024 * 1024) throw new Error('Terrain geometry exceeds the prototype memory budget');
    const buffer = new ArrayBuffer(bytes / 32 * 20);
    const packed = new DataView(buffer);
    let offset = 0;
    const ranges = batches.map(({vertices, ...batch}) => {
      const first = offset / 20;
      for (let i=0; i<vertices.length; i+=8, offset+=20) {
        packed.setFloat32(offset,vertices[i],true);
        packed.setFloat32(offset+4,vertices[i+1],true);
        packed.setInt16(offset+8,Math.round(vertices[i+2]*8192),true);
        packed.setInt16(offset+10,Math.round(vertices[i+3]*8192),true);
        for (let k=0;k<3;k++) packed.setUint8(offset+12+k,Math.round(vertices[i+4+k]*255));
        packed.setFloat32(offset+16,vertices[i+7],true);
      }
      return {...batch,first,count:offset/20-first};
    });
    const contours = data.features.filter(feature => feature.layer === 'contours');
    const ctx = new OffscreenCanvas(1,1).getContext('2d');
    const labels = Object.fromEntries([5,10,20].map(interval => [interval,contourLabelLayout(ctx,contours,1.6,interval)]));
    self.postMessage({buffer,ranges,labels},[buffer]);
  } catch (error) {
    self.postMessage({error:String(error)});
  }
};
