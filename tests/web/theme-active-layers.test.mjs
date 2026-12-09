import test from "node:test";
import assert from "node:assert/strict";
import {selectThemeLayers,themeFilterMatches} from "../../src/HikingGuide.App/Map/Web/theme-active-layers.js";
import {updateThemePreview} from "../../src/HikingGuide.App/Map/Web/theme-renderer.js";

const equal = (key,value) => ["==",["to-string",["get",key]],value];
function rules(layers) {
  return {layers:layers.map(([id,sourceLayer,filter,minZoom=0,maxZoom=24])=>({id,sourceLayer,filter,minZoom,maxZoom}))};
}
function choose(theme, tags, zoom=15) {
  return selectThemeLayers(theme,zoom,name=>(tags[name] ?? []).map(properties=>({properties}))).active.map(l=>l.id);
}

test("keeps exact child conditions, valid alternatives, and XML pass order",()=>{
  const theme = rules([
    ["casing","roads",equal("highway","path")],
    ["other","roads",equal("highway","motorway")],
    ["width","roads",["all",equal("highway","path"),["any",equal("sac_scale","alpine"),equal("tracktype","grade2")]]],
    ["label","roads",["all",equal("highway","path"),["has","name"]]]
  ]);
  assert.deepEqual(choose(theme,{roads:[{highway:"path",tracktype:"grade2",name:"小径"},{highway:"road",sac_scale:"alpine"}]}),
    ["casing","width","label"]);
});

test("indexed tag alternatives retain all values and do not narrow cross-field alternatives",()=>{
  const theme = rules([
    ["road","roads",["any",equal("highway","path"),equal("highway","track")]],
    ["either","roads",["any",equal("highway","motorway"),equal("surface","stone")]],
    ["absent","roads",["any",equal("surface","paved"),["!",["has","surface"]]]]
  ]);
  assert.deepEqual(choose(theme,{roads:[{highway:"track",surface:"stone"},{highway:"residential"}]}),
    ["road","either","absent"]);
  assert.deepEqual(choose(theme,{roads:[{highway:"residential",surface:"earth"}]}),[]);
});

test("honors negation, missing field, numeric values, source and zoom bounds",()=>{
  const theme = rules([
    ["missing","roads",["any",["!",["has","tunnel"]],equal("tunnel","no")]],
    ["number","roads",equal("layer","3")],
    ["lower","roads",true,1,14],
    ["water","waterways",true]
  ]);
  assert.deepEqual(choose(theme,{roads:[{highway:"path",layer:3}]}),["missing","number"]);
  assert.deepEqual(choose(theme,{roads:[{highway:"path",layer:3,tunnel:"yes"}]}),["number"]);
});

test("unknown expressions stay eligible for native MapLibre evaluation",()=>{
  const theme = rules([["future","roads",["all",equal("highway","motorway"),["future-expression"]]]]);
  assert.deepEqual(choose(theme,{roads:[{highway:"path"}]}),["future"]);
});

test("point name rules keep the dedicated caption and preserve tourist fallback names",()=>{
  const text = {"text-field":["get","name"]};
  const theme = {layers:[
    {id:"older",filter:equal("tourism","camp_site"),linkedName:true,minZoom:15},
    {id:"fallback",filter:["has","tourism"],minZoom:17},
    {id:"camp",filter:equal("tourism","camp_site"),linkedName:true,minZoom:12,maxZoom:19},
    {id:"elevation",filter:equal("tourism","camp_site"),pointName:false,minZoom:12,
      layout:{"text-field":["get","ele"]}}
  ].map((layer,order)=>({pointName:true,sourceLayer:"pois",minZoom:0,maxZoom:24,layout:text,order,...layer}))};
  const camp={tourism:"camp_site",name:"联B小营地",ele:1100};
  const other={tourism:"picnic_site",name:"野餐点"};
  const drawn = (tags,zoom) => selectThemeLayers(theme,zoom,()=>[camp,other].map(properties=>({properties})))
    .active.filter(layer=>layer.minZoom<=zoom && zoom<layer.maxZoom && themeFilterMatches(layer.filter,tags))
    .map(layer=>layer.id);
  assert.deepEqual(drawn(camp,17),["camp","elevation"]);
  assert.deepEqual(drawn(other,17),["fallback"]);
  assert.deepEqual(drawn(camp,19),["older","elevation"]);
});

test("one preview edit uses one property write and ignores obsolete edits",()=>{
  const layer={id:"geodesk-base-xml-r1",spec:{paint:{"line-width":1}},originalSpec:{paint:{"line-width":1}}};
  const slot={slot:"base",vectorTheme:"abc",vectorLayers:[layer]};
  const writes=[];
  const map={setPaintProperty:(...arguments_)=>writes.push(arguments_)};
  const patches=[{id:"r1",kind:"paint",property:"line-width",value:3}];
  assert.equal(updateThemePreview(map,slot,{revision:"abc",sequence:2,patches}).affected,1);
  assert.equal(updateThemePreview(map,slot,{revision:"abc",sequence:1,patches}).accepted,false);
  assert.deepEqual(writes,[["geodesk-base-xml-r1","line-width",3]]);
  assert.equal(updateThemePreview(map,slot,{revision:"abc",sequence:3,
    patches:[{...patches[0],reset:true}]}).affected,1);
  assert.deepEqual(writes.at(-1),["geodesk-base-xml-r1","line-width",1]);
});
test("map picking evaluates geometry along with the selected feature tags", () => {
    const filter = ["all", ["==", ["geometry-type"], "Polygon"],
        ["==", ["to-string", ["get", "landuse"]], "forest"]];
    assert.equal(themeFilterMatches(filter, {landuse: "forest"}, "MultiPolygon"), true);
    assert.equal(themeFilterMatches(filter, {landuse: "forest"}, "LineString"), false);
    assert.equal(themeFilterMatches(filter, {landuse: "meadow"}, "Polygon"), false);
});
