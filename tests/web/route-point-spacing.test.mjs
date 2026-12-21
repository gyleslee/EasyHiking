import test from "node:test";
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { runInNewContext } from "node:vm";

const source = readFileSync(new URL("../../src/HikingGuide.App/Map/Web/map.js", import.meta.url),"utf8");
const thin = runInNewContext(source.slice(source.indexOf("function spacedRoutePoints"),source.indexOf("function drawRoutePoints"))+";spacedRoutePoints");
test("planning keeps both ends, retains control points and restores detail on zoom",()=>{
  const points=Array.from({length:1001},(_,i)=>({properties:{role:i===0?"Start":i===1000?"End":"Via"},geometry:{coordinates:[i,0]}}));
  const original=structuredClone(points);
  let previous=0;
  for(const z of [5,10,15,18,22]){
    const k=2**(z-16),gap=Math.max(44,88-2*z);
    const visible=thin(points,([x,y])=>({x:x*k,y}),gap);
    assert.equal(visible[0],points[0]);
    assert.equal(visible.at(-1),points.at(-1));
    assert.ok(visible.length>=previous);
    if(z===5)assert.equal(visible.length,2);
    for(let i=1;i<visible.length&&visible.length>2;i++)
      assert.ok((visible[i].geometry.coordinates[0]-visible[i-1].geometry.coordinates[0])*k>=gap);
    previous=visible.length;
  }
  assert.equal(previous,points.length);
  assert.deepEqual(points,original);
});

test("route preview defaults to endpoints and preserves lines and labels",()=>{
 const code=source.slice(source.indexOf('case "SetRoutePreview":'),source.indexOf('case "BeginTrackEdit":'));
 const points={features:['Start','Via','End'].map(role=>({properties:{role}}))};
 for(const showVia of [undefined,false,true]){
  let visible,lines;
  runInNewContext('switch("SetRoutePreview"){'+code+'}',{command:{},accepts:()=>true,
   map:{getSource:()=>({setData:data=>lines=data})},payload:{legs:123,points,showVia},setRoutePoints:data=>visible=data});
  assert.equal(lines,123);
  assert.deepEqual(Array.from(visible.features,f=>f.properties.role),showVia?['Start','Via','End']:['Start','End']);
  assert.equal(points.features.length,3);
 }
});
