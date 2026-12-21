import {keepRoadDetail} from './vector-road-lod.js';
import { addThemeLayers, removeThemeLayer, themeProbeId } from "./theme-renderer.js";

const genericColors = {
  water:"#92c8e6", waterway:"#5f9cbd", landcover:"#c8dbaf", landuse:"#d5dfb9",
  building:"#d7c5b5", buildings:"#d7c5b5", transportation:"#f9f5da", roads:"#f9f5da",
  boundary:"#8b77a9", boundaries:"#8b77a9", earth:"#e8e4d6", land:"#e8e4d6"
};
const nativeLayers=new Set(["roads","waterways","water","landcover","landuse","buildings","places","city_admin_labels","pois","boundaries","routes","map_lines","contours"]);
function selectCategories(layers, member) {
  if (!member.categories?.length) return layers;
  const requested = new Set(member.categories);
  const roles = new Map([["道路","roads"],["徒步路线","routes"],["山峰垭口","pois"],
    ["水源","pois"],["地名","places"],["河流溪流","waterways"],["水域","water"],["植被","landcover"],["建筑","buildings"]]);
  return layers.filter(layer=>{
    const target=member.schema?.[layer.name]??layer.name;
    const categoryTarget=target==="city_admin_labels"?"places":target;
    return requested.has(layer.name) || [...requested].some(category=>roles.get(category)===categoryTarget);
  });
}
function categoryFilter(member, layer) {
  if (member.schema?.[layer] !== "pois" && layer !== "pois") return null;
  if (member.categories.includes(layer)) return null;
  const rules=[];
  if(member.categories.includes("山峰垭口")) rules.push(["in",["get","natural"],["literal",["peak","saddle"]]],["==",["get","mountain_pass"],"yes"]);
  if(member.categories.includes("水源")) rules.push(["in",["get","natural"],["literal",["spring","hot_spring"]]],["==",["get","amenity"],"drinking_water"]);
  return rules.length?["any",...rules]:null;
}
function remap(value, fields) {
  if (!Array.isArray(value)) return value;
  if (value[0]==="literal") return value;
  if ((value[0]==="get"||value[0]==="has")&&typeof value[1]==="string")
    return [value[0],fields?.[value[1]]??value[1],...value.slice(2).map(v=>remap(v,fields))];
  return value.map(child=>remap(child,fields));
}
export function adaptMountedTheme(theme, info) {
  if (!theme) return null;
  const mappings=new Map();
  for(const layer of selectCategories(info.layers,info)) {
    const target=info.schema?.[layer.name]??(nativeLayers.has(layer.name)?layer.name:null);
    if (!target) continue;
    if (!mappings.has(target)) mappings.set(target,[]);
    mappings.get(target).push({
      sourceLayer:layer.name,
      subset:info.categories?.length ? categoryFilter(info,layer.name) : null
    });
  }
  const fields = info.fields && Object.keys(info.fields).length ? info.fields : null;
  const layers=[];
  for(const rule of theme.layers) for(const {sourceLayer,subset} of mappings.get(rule.sourceLayer) ?? []) {
    const filter = subset && rule.filter ? ["all",rule.filter,subset] : subset ?? rule.filter;
    layers.push({...rule,id:rule.id+"-mounted-"+layers.length,sourceLayer,
      filter:fields ? remap(filter,fields) : filter,
      layout:fields ? Object.fromEntries(Object.entries(rule.layout??{}).map(([id,v])=>[id,remap(v,fields)])) : rule.layout});
  }
  return layers.length?{...theme,revision:theme.revision+JSON.stringify([info.schema,info.fields,info.categories]),layers}:null;
}

function genericDefinitions(layer) {
  const mask=layer.geometryMask||14;
  const color=genericColors[layer.name]??"#b7c4c9";
  const kinds=[];
  if(mask&8)kinds.push(["fill","area","Polygon",{"fill-color":color,"fill-opacity":.82}]);
  if(mask&4)kinds.push(["line","detail","LineString",{"line-color":genericColors[layer.name]??"#6f8799","line-opacity":.92,
    "line-width":["interpolate",["linear"],["zoom"],5,.65,13,1.5,18,3]}]);
  if(mask&2)kinds.push(["circle","label","Point",{"circle-color":"#627e83","circle-opacity":.88,"circle-radius":2.6,
    "circle-stroke-color":"#f9faf9","circle-stroke-width":.8,"circle-stroke-opacity":.9}]);
  if(layer.fields.some(key=>key==="name"||key==="name:latin"))
    kinds.push(["symbol","label","Point",{"text-color":"#253139","text-opacity":1,"text-halo-color":"#fff","text-halo-width":1}]);
  return kinds;
}

function syncVectorFallback(map, state, layers, opacity, visible) {
  const keys=[];
  state.filters??=new Map();
  const visualsChanged=state.appliedOpacity!==opacity||state.appliedVisibility!==visible;
  for(const l of layers) for(const [type, phase, geometry, style] of genericDefinitions(l)) {
    const id=state.id+"-generic-"+encodeURIComponent(l.name)+"-"+type;
    const applicable=(state.vectorLayers??[]).filter(item=>item.rule&&item.spec?.type===type&&item.spec["source-layer"]===l.name);
    const exclude=applicable.map(item=>item.spec.filter).filter(Array.isArray);
    const filter=["all",["==",["geometry-type"],geometry]];
    const category=state.member.categories?.length?categoryFilter(state.member,l.name):null;
    if(category)filter.push(remap(category,state.member.fields));
    if(exclude.length)filter.push(["!",["any",...exclude]]);
    const exists=!!map.getLayer(id);
    const filterSignature=JSON.stringify(filter);
    if(!exists){
      const layout=type==="symbol"?{"text-field":["coalesce",["get","name"],["get","name:latin"],""],"text-size":11}:{};
      map.addLayer({id,source:state.id,"source-layer":l.name,type,layout,paint:style,filter});
    }else if(state.filters.get(id)!==filterSignature)map.setFilter(id,filter);
    state.filters.set(id,filterSignature);
    if(!exists||visualsChanged){
      map.setLayoutProperty(id,"visibility",visible?"visible":"none");
      for(const [key,value] of Object.entries(style)) if(key.endsWith("opacity"))map.setPaintProperty(id,key,value*opacity);
    }
    keys.push({id,phase});
  }
  for(const old of state.generic??[])if(!keys.some(layer=>layer.id===old.id))removeThemeLayer(map,old.id);
  const changed = keys.length !== state.generic.length || keys.some((layer,index)=>layer.id!==state.generic[index]?.id);
  state.generic=keys;
  state.appliedOpacity=opacity;
  state.appliedVisibility=visible;
  return changed;
}

function dispose(map,state) {
  for(const l of [...state.generic??[],...state.vectorLayers??[]]) removeThemeLayer(map,l.id);
  removeThemeLayer(map,themeProbeId(state.id));
  if(map.getSource(state.id))map.removeSource(state.id);
}

export function configureMountedSlot(map,slot,value) {
  const previous=slot.mounted??[];
  const members=value?.offline??[];
  const next=[];
  for(const [index,member] of members.entries()){
    const id="mounted-"+slot.slot+"-"+(member.memberKey??index);
    const tiles = member.templates ?? [member.url];
    const signature=JSON.stringify([tiles,member.isVector,member.minZoom,member.maxZoom,member.tileSize,member.bounds,member.layers]);
    let state=previous.find(item=>item.id===id);
    if(state?.signature!==signature||!map.getSource(id)){
      if(state)dispose(map,state);
      const source={type:member.isVector?"vector":"raster",tiles,minzoom:member.minZoom,maxzoom:member.maxZoom};
      if(member.bounds?.length===4 && member.bounds[0]<member.bounds[2] && member.bounds[1]<member.bounds[3])
        source.bounds=member.bounds;
      if(!member.isVector)source.tileSize=member.tileSize;
      map.addSource(id,source);
      if(member.isVector) keepRoadDetail(map,id);
      state={id,signature,slot:id,vectorLayers:[],generic:[],themeImages:[]};
    }
    state.member=member;
    state.baseBackground = slot.slot === "base" && !value.offlineBase && index === 0 && /hikingguide-(mapsforge|geodesk)\.local\//.test(member.url);
    state.opacity=Math.min(1,Math.max(0,(value.opacity??1)*member.opacity));
    state.visible=!!value.visible;
    if(member.isVector) applyMountedVector(map,state);
    else {
      const layer=id+"-raster";
      state.online = !!member.online;
      if(!map.getLayer(layer))map.addLayer({id:layer,type:"raster",source:id,paint:{"raster-fade-duration":0}});
      map.setPaintProperty(layer,"raster-opacity",state.opacity);
      map.setLayoutProperty(layer,"visibility",state.visible?"visible":"none");
      state.generic=[{id:layer,phase:slot.slot!=="base"&&member.aboveContours?"rasterAbove":"area"}];
    }
    next.push(state);
  }
  for(const old of previous)if(!next.some(item=>item.id===old.id))dispose(map,old);
  slot.mounted=next;
}
export function applyMountedVector(map,state,preview=undefined) {
  const member=state.member;
  const selected=preview===undefined?member.theme:preview;
  if(state.adaptedMember!==member||state.adaptedTheme!==selected){
    state.adaptation=adaptMountedTheme(selected,member);
    state.adaptedTheme=selected;
    state.adaptedMember=member;
  }
  const theme=state.adaptation;
  let changed = false;
  if(theme) {
    state.vectorTheme=theme.revision;
    changed = addThemeLayers(map,state,state.id,theme,{opacity:state.opacity,visible:state.visible,baseBackground:state.baseBackground,vectorProbeLayer:member.layers[0]?.name});
  } else {
    changed = state.vectorLayers.length !== 0;
    for(const l of state.vectorLayers??[])removeThemeLayer(map,l.id);
    removeThemeLayer(map,themeProbeId(state.id));
    state.vectorLayers=[];state.themeImages=[];state.vectorTheme=null;
  }
  // Native MAP/GOL themes supply the complete style, just as they do when
  // loaded directly. Generic labels would compete with themed symbols.
  const nativeTheme = theme && /hikingguide-(mapsforge|geodesk)\.local\//.test(member.url);
  if (nativeTheme && !state.generic.length) return changed;
  return syncVectorFallback(map,state,nativeTheme ? [] : selectCategories(member.layers,member),state.opacity,state.visible) || changed;
}
const phaseOrder = ["area", "rasterAbove", "detail", "route", "label"];
export function mountedLayers(slot, stackMembers = false) {
  return (slot.mounted??[]).flatMap(state => {
    const layers = [...state.generic, ...state.vectorLayers];
    return stackMembers ? layers.sort((a, b) => phaseOrder.indexOf(a.phase) - phaseOrder.indexOf(b.phase)) : layers;
  });
}
