import {selectThemeLayers} from "./theme-active-layers.js";

const decodedImages = new Map();
const work = {selectionMilliseconds:0, createMilliseconds:0, removeMilliseconds:0,
  updateMilliseconds:0, created:0, removed:0, updated:0, selections:0, peakEligible:0, peakActive:0};
export function themeWorkMetrics() {return {...work};}
const opacityKeys = {background:["background-opacity"],fill:["fill-opacity"],line:["line-opacity"],
  circle:["circle-opacity","circle-stroke-opacity"],symbol:["text-opacity","icon-opacity"]};
const same = (previous, current) => previous === current || (previous != null && current != null &&
  typeof previous === "object" && typeof current === "object" && JSON.stringify(previous) === JSON.stringify(current));

export function themeProbeId(source) {return source+"-style-probe";}

export function updateThemePreview(map,slot,{revision,sequence,patches}) {
  if (slot.vectorTheme !== revision || !Number.isSafeInteger(sequence) ||
      sequence <= (slot.previewSequence ?? -1)) return {accepted:false,affected:0,milliseconds:0};
  const started=performance.now();
  slot.previewSequence=sequence;
  slot.previewProperties ??= new Map();
  const entries=new Map(slot.vectorLayers.map(layer=>[layer.id,layer]));
  const affected=new Set();
  for (const patch of patches) {
    if (patch.kind !== "paint" && patch.kind !== "layout") continue;
    const id="geodesk-"+slot.slot+"-xml-"+patch.id;
    const key=patch.kind+":"+patch.property;
    if (!slot.previewProperties.has(id)) slot.previewProperties.set(id,new Map());
    const pending=slot.previewProperties.get(id);
    if (patch.reset) pending.delete(key);
    else pending.set(key,patch);
    if (!pending.size) slot.previewProperties.delete(id);
    const entry=entries.get(id);
    if (!entry?.spec) continue;
    const value=patch.reset ? entry.originalSpec[patch.kind][patch.property] : patch.value;
    if (same(entry.spec[patch.kind][patch.property],value)) continue;
    if (patch.kind==="paint") map.setPaintProperty(id,patch.property,value ?? null);
    else map.setLayoutProperty(id,patch.property,value ?? null);
    entry.spec[patch.kind][patch.property]=value;
    affected.add(id);
  }
  const milliseconds=performance.now()-started;
  work.updated+=affected.size;
  work.updateMilliseconds+=milliseconds;
  return {accepted:true,affected:affected.size,milliseconds};
}

export function removeThemeLayer(map,id) {
  if (!map.getLayer(id)) return;
  const time = performance.now();
  map.removeLayer(id);
  work.removed++;
  work.removeMilliseconds += performance.now() - time;
}
let requestedImages = 0, reusedImages = 0, failedImages = 0, decodedBytes = 0, decodeMilliseconds = 0;

export function themeImageMetrics() {
  return { requestedImages, reusedImages, failedImages, cached: decodedImages.size, decodedBytes, decodeMilliseconds };
}

// Preserve the light knockout and antialiasing of the original resource.
function tintThemeIcon(bitmap, color) {
  if (!/^#(?:[a-f\d]{3}|[a-f\d]{6}|[a-f\d]{8})$/i.test(color || "")) return bitmap;
  const hex = color.length === 4 ? [...color.slice(1)].map(ch=>ch+ch).join("") : color.slice(1);
  const channels = [0,2,4].map(i=>Number.parseInt(hex.slice(i,i+2),16));
  const alpha = hex.length === 8 ? Number.parseInt(hex.slice(6),16)/255 : 1;
  const pixels = bitmap.data;
  for (let i = 0; i < pixels.length; i += 4) {
    if (!pixels[i+3]) continue;
    const white = Math.min(pixels[i],pixels[i+1],pixels[i+2])/255;
    for (let channel = 0; channel < 3; channel++)
      pixels[i+channel] = Math.round(channels[channel]*(1-white)+255*white);
    pixels[i+3] = Math.round(pixels[i+3]*alpha);
  }
  return bitmap;
}

async function decodeImage({url, width, height, tint}) {
  const response = await fetch(url);
  if (!response.ok) throw new Error("主题图片 HTTP " + response.status);
  const blob = await response.blob();
  const objectUrl = URL.createObjectURL(blob);
  try {
    const image = new Image();
    image.src = objectUrl;
    await image.decode();
    let w = width || Math.max(1, Math.round(height * image.naturalWidth / image.naturalHeight));
    let h = height || Math.max(1, Math.round(width * image.naturalHeight / image.naturalWidth));
    w = Math.min(w, 256); h = Math.min(h, 256);
    const canvas = new OffscreenCanvas(w * 2, h * 2);
    const context = canvas.getContext("2d", {willReadFrequently:true});
    context.drawImage(image, 0, 0, w * 2, h * 2);
    return tintThemeIcon(context.getImageData(0, 0, w * 2, h * 2), tint);
  } finally { URL.revokeObjectURL(objectUrl); }
}

function resource(image) {
  if (decodedImages.has(image.id)) {
    reusedImages++;
    const value = decodedImages.get(image.id);
    decodedImages.delete(image.id);
    decodedImages.set(image.id, value);
    return value.promise;
  }
  requestedImages++;
  const start = performance.now();
  const entry = {promise:null, bytes:0};
  entry.promise = decodeImage(image).then(bitmap => {
    decodeMilliseconds += performance.now() - start;
    if (decodedImages.get(image.id) === entry) {
      entry.bytes = bitmap.data.byteLength;
      decodedBytes += entry.bytes;
      trimImages();
    }
    return bitmap;
  }).catch(error => {
    failedImages++;
    if (decodedImages.get(image.id) === entry) decodedImages.delete(image.id);
    throw error;
  });
  decodedImages.set(image.id, entry);
  trimImages();
  return entry.promise;
}

function trimImages() {
  while (decodedImages.size > 600 || decodedBytes > 64 * 1024 * 1024) {
    const key = decodedImages.keys().next().value;
    decodedBytes -= decodedImages.get(key).bytes;
    decodedImages.delete(key);
  }
}

export function releaseThemeImages(map, slots) {
  const needed = new Set(slots.flatMap(slot => slot.themeImages || []));
  for (const id of map.listImages()) if (id.startsWith("eh-") && !needed.has(id)) map.removeImage(id);
}

export function addThemeLayers(map, slot, source, theme, value) {
  const prefix = source + "-xml-";
  const opacity = value.opacity ?? 1;
  const visible = value.visible ? "visible" : "none";
  const zoom = Math.floor(map.getZoom());
  slot.themeZoom = zoom;
  const probe = themeProbeId(source);
  if (!map.getLayer(probe)) map.addLayer({id:probe,source,"source-layer":value.vectorProbeLayer??"pois",type:"circle",
    layout:{visibility:visible},paint:{"circle-opacity":0,"circle-radius":0}});
  const start = performance.now();
  const selected = value.visible
    ? selectThemeLayers(theme,zoom,name=>map.querySourceFeatures(source,{sourceLayer:name}))
    : {active:[],eligible:0,features:0};
  // MapLibre places the topmost symbol layers first. Preserve XML ordering
  // within each group, and reserve space for names associated with icons.
  const placementOrder = layer => layer.linkedName ? 2 : layer.layout["icon-image"] ? 1 : 0;
  const wanted = selected.active.toSorted((a,b) => placementOrder(a) - placementOrder(b));
  // Keep the last valid coverage during a camera or source reload. Tile events
  // will reconcile once the new viewport's data is available.
  const retain = value.visible && selected.features === 0 && !map.isSourceLoaded(source);
  work.selectionMilliseconds += performance.now() - start;
  work.selections++;
  work.peakEligible = Math.max(work.peakEligible,selected.eligible);
  work.peakActive = Math.max(work.peakActive,wanted.length);
  if (retain && slot.vectorLayers.some(l=>l.rule) && slot.appliedTheme === theme.revision) return false;
  const desired = new Set(wanted.map(l=>prefix+l.id));
  const showDefaultTracknet = value.vectorMaxZoom === 21 && theme.builtInDisplay &&
    !theme.layers.some(layer => layer.sourceLayer === "contours");
  if (showDefaultTracknet) desired.add(source+"-map-tracknet");
  const showBackground = (slot.slot === "base" && !value.offlineBase) || value.baseBackground;
  if (showBackground) desired.add(source+"-background");
  const kept = new Map();
  let removed = false;
  for (const layer of slot.vectorLayers) {
    if (desired.has(layer.id) && map.getLayer(layer.id)) kept.set(layer.id,layer);
    else { removeThemeLayer(map,layer.id); removed = true; }
  }
  slot.vectorLayers = [];
  const previousTheme = slot.appliedTheme;
  slot.appliedTheme = theme.revision;
  let changed = removed || kept.size !== desired.size;
  const add = (spec, phase, paintKeys, rule) => {
    const originalSpec={paint:{...spec.paint},layout:{...spec.layout}};
    for (const patch of slot.previewProperties?.get(spec.id)?.values() ?? [])
      spec[patch.kind][patch.property]=patch.value;
    let previous = kept.get(spec.id)?.spec;
    const incompatible = previous && (previous.type !== spec.type || previous["source-layer"] !== spec["source-layer"]);
    if (incompatible) {removeThemeLayer(map,spec.id); previous=null;}
    const time = performance.now();
    if (!previous) {
      map.addLayer(spec);
      work.created++;
      work.createMilliseconds += performance.now() - time;
      changed = true;
    } else if (previousTheme !== theme.revision || previous.layout.visibility !== visible ||
        !same(previous.filter,spec.filter) ||
        !paintKeys.every(key=>previous.paint[key] === spec.paint[key])) {
      let count = 0;
      for (const kind of ["paint","layout"])
        for (const key of new Set([...Object.keys(previous[kind]),...Object.keys(spec[kind])])) {
          if (same(previous[kind][key],spec[kind][key])) continue;
          if (kind === "paint") map.setPaintProperty(spec.id,key,spec.paint[key] ?? null);
          else map.setLayoutProperty(spec.id,key,spec.layout[key] ?? null);
          count++;
        }
      if (!same(previous.filter,spec.filter)) {map.setFilter(spec.id,spec.filter ?? null); count++;}
      if (previous.minzoom !== spec.minzoom || previous.maxzoom !== spec.maxzoom) {
        map.setLayerZoomRange(spec.id,spec.minzoom,spec.maxzoom);
        count++;
      }
      if (count) work.updated++;
      work.updateMilliseconds += performance.now() - time;
    }
    if (kept.get(spec.id)?.phase !== phase) changed = true;
    if (map.getLayer(spec.id)) slot.vectorLayers.push({id:spec.id,phase,paintKeys,rule,spec,originalSpec});
  };
  if (showBackground) {
    add({id:source+"-background",type:"background",
      layout:{visibility:visible},paint:{"background-color":theme.background,"background-opacity":opacity}},
      "area",["background-opacity"],null);
  }
  if (showDefaultTracknet)
    add({id:source+"-map-tracknet",source,type:"line","source-layer":"roads",minzoom:8,
      filter:["has","tracknet"],layout:{visibility:visible},paint:{"line-color":"#775caa","line-opacity":opacity*.45,
        "line-width":["interpolate",["linear"],["zoom"],8,.35,14,.55,18,1.2]}},
      "detail",["line-opacity"],null);
  const usedImages = new Set();
  for (const layer of wanted) {
    const id = prefix + layer.id;
    const previous = kept.get(id);
    for (const image of [layer.layout["icon-image"],layer.paint["fill-pattern"],layer.paint["line-pattern"]])
      if (image) usedImages.add(image);
    if (previous?.themeLayer === layer && previous.opacity === opacity &&
        previous.spec.layout.visibility === visible) {
      slot.vectorLayers.push(previous);
      continue;
    }
    const paintKeys = opacityKeys[layer.type];
    const paint = {...layer.paint};
    for (const key of paintKeys) paint[key] = (typeof paint[key] === "number" ? paint[key] : 1) * opacity;
    // Worker layout uses tile zoom, which can be capped below camera zoom.
    // Preloaded adjacent line styles must switch together in screen space.
    const line = layer.type === "line";
    if (line) paint["line-opacity"] = ["step", ["zoom"], 0, layer.minZoom,
      paint["line-opacity"], layer.maxZoom, 0];
    add({id,source,type:layer.type,"source-layer":layer.sourceLayer,
      metadata:{"easyhiking:rule":layer.ruleId, "easyhiking:phase":layer.phase},
      minzoom:line ? 0 : layer.minZoom,maxzoom:line ? 24 : layer.maxZoom,filter:layer.filter,
      layout:{...layer.layout,visibility:visible},paint},layer.phase,paintKeys,layer.ruleId);
    const current = slot.vectorLayers.at(-1);
    if (current?.id === id) {
      current.themeLayer = layer;
      current.opacity = opacity;
    }
  }
  const queue = theme.images.filter(image=>usedImages.has(image.id));
  const imageKey = queue.map(image=>image.id).join("|");
  slot.themeImages = [...usedImages];
  if (slot.themeImageKey === imageKey && slot.imageRevision === theme.revision) return changed;
  slot.themeImageKey = imageKey;
  slot.imageRevision = theme.revision;
  const revision = slot.vectorTheme;
  const generation = (slot.imageGeneration ?? 0) + 1;
  slot.imageGeneration = generation;
  const active = () => slot.vectorTheme === revision && slot.imageGeneration === generation;
  for (let worker = 0; worker < 6; worker++) {
    void (async () => {
      while (queue.length && active()) {
        const image = queue.shift();
        if (map.hasImage(image.id)) continue;
        try {
          const bitmap = await resource(image);
          if (active() && !map.hasImage(image.id)) map.addImage(image.id, bitmap, {pixelRatio:2});
        } catch (error) {
          slot.themeImageKey = null;
          console.warn("G3 主题资源",image.id,error.message);
        }
      }
    })();
  }
  return changed;
}
