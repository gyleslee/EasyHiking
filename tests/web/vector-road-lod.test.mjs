import test from 'node:test';
import assert from 'node:assert/strict';
import {keepRoadDetail} from '../../src/HikingGuide.App/Map/Web/vector-road-lod.js';
import {addThemeLayers} from '../../src/HikingGuide.App/Map/Web/theme-renderer.js';
import {roadOpacityAt} from '../../src/HikingGuide.App/Map/Web/osm-roads.js';

test('Z14/50° and Z15/53° keep the same road detail across the view',()=>{
 for(const maxzoom of [14,15,21]){
  const source={type:'vector',maxzoom};
  keepRoadDetail({getSource:()=>source},'roads');
  for(const [z,pitch] of [[14,50],[15,53],[16,60]]){
   const h=Math.cos(pitch*Math.PI/180);
   for(const angle of [-18,0,18]){
    const x=h*Math.tan((pitch+angle)*Math.PI/180);
    assert.equal(source.calculateTileZoom(z,x,h,1),z);
   }
   assert.ok(source.calculateTileZoom(z,32,h,1)<maxzoom);
  }
 }
});
for(const highway of ['path','footway','steps','track','bridleway','cycleway','service','residential','primary','motorway']){
 test(highway+' switches at camera zoom even on lower native tiles',()=>{
  const specs=new Map();
  const map={getZoom:()=>14,getLayer:id=>specs.get(id),addLayer:l=>specs.set(l.id,l),
    querySourceFeatures:()=>[{properties:{highway}}]};
  const layers=[14,15].map(z=>({id:String(z),ruleId:'road',sourceLayer:'roads',type:'line',phase:'detail',
    minZoom:z,maxZoom:z+1,layout:{},paint:{'line-opacity':0.5},filter:['==','highway',highway]}));
  addThemeLayers(map,{vectorLayers:[]},'base',{layers,images:[],revision:1},{visible:true,opacity:0.8});
  const lines=[...specs.values()].filter(l=>l.type==='line');
  assert.equal(lines.length,2);
  assert.ok(lines.every(l=>l.minzoom<=13&&l.maxzoom>15));
  for(const z of [13.99,14,14.99,15,16])
   assert.equal(lines.reduce((sum,l)=>sum+roadOpacityAt(l.paint['line-opacity'],z),0),z>=14&&z<16?0.4:0);
 });
}
