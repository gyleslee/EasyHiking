import {keepRoadDetail} from './vector-road-lod.js';
import { addThemeLayers, removeThemeLayer, themeProbeId } from "./theme-renderer.js";

// G2 内置验证样式
const definitions = [
  ["landcover", "fill", "area", "#d5e4bd", 7],
  ["landuse", "fill", "area", "#e9e2d1", 8],
  ["water", "fill", "area", "#9acae4", 5],
  ["buildings", "fill", "area", "#c6b2ac", 13],
  ["boundaries", "line", "detail", "#8a73a3", 8],
  ["waterways", "line", "detail", "#4b9bc4", 6],
  ["roads", "line", "detail", "#efe0a1", 5],
  ["routes", "line", "detail", "#7561b2", 12],
  ["contours", "line", "detail", "#a8794c", 12],
  ["pois", "symbol", "label", "#4f3d29", 12],
  ["places", "symbol", "label", "#352d26", 5]
];
const waterWidth = ["interpolate", ["linear"], ["zoom"], 6, .65, 13, 1.55, 19, 3];
const roadWidth = ["interpolate", ["linear"], ["zoom"], 6, .85, 12, 1.6, 17, 3.2, 21, 5];
const minorRoad = ["match", ["get", "highway"], ["path", "footway", "steps", "bridleway", "track"], true, false];

export function configureGeoDeskSlot(map, slot, value) {
  const template = value?.vector || null;
  const theme = template ? value?.theme : null;
  const revision = theme?.revision || null;
  const source = "geodesk-" + slot.slot;
  const settingsChanged = slot.value?.visible !== value?.visible || slot.value?.opacity !== value?.opacity;
  if (slot.vectorTemplate !== template || (!!slot.vectorTheme !== !!theme)) {
    for (const layer of slot.vectorLayers || []) removeThemeLayer(map,layer.id);
    removeThemeLayer(map,themeProbeId(source));
    if (slot.vectorTemplate !== template) {
      if (map.getSource(source)) map.removeSource(source);
      if (template) map.addSource(source, {type: "vector", tiles: [template], minzoom: 0, maxzoom: value?.vectorMaxZoom ?? 14});
      if (template) keepRoadDetail(map,source);
    }
    slot.vectorLayers = [];
    slot.themeImages = [];
    slot.vectorTemplate = template;
    slot.vectorTheme = revision;
    slot.appliedTheme = null;
    slot.themeImageKey = null;
    slot.previewProperties = null;
    slot.previewSequence = -1;
    if (theme) {
      addThemeLayers(map, slot, source, theme, value);
      return;
    }
    else if (template) {
      if (slot.slot === "base" && !value.offlineBase) {
        const id = source + "-background";
        map.addLayer({id, type:"background", paint:{"background-color":"#f5f1e6"}});
        slot.vectorLayers.push({id, phase:"area", paintKeys:["background-opacity"]});
      }
      for (const [layer, type, phase, color, minzoom] of definitions) {
        if (layer === "contours" && value?.vectorMaxZoom !== 21) continue;
        const id = source + "-" + layer;
        const spec = {id, type, source, "source-layer": layer, minzoom, paint:{}, layout:{}};
        let opacity;
        if (type === "fill") {
          spec.paint = {"fill-color":color, "fill-antialias":true};
          opacity = ["fill-opacity"];
        } else if (type === "line") {
          spec.layout = {"line-join":"round", "line-cap":"round"};
          spec.paint = {"line-color":color, "line-width":waterWidth};
          if (layer === "roads") {
            spec.paint["line-width"] = roadWidth;
            spec.paint["line-color"] = ["case", minorRoad, "#a67752",
              ["match", ["get","highway"], ["motorway", "trunk"], "#da9c46",
                ["primary", "secondary"], "#eab95f", "#fbf6e5"]];
          }
          if (layer === "routes" || layer === "boundaries") spec.paint["line-dasharray"] = [3,2];
          opacity = ["line-opacity"];
        } else {
          const title = ["coalesce", ["get","name:zh"], ["get","name"], ""];
          const mountain = ["match", ["get","natural"], ["peak","saddle"], true, false];
          const pass = ["any", ["==", ["get","natural"], "saddle"], ["has","mountain_pass"]];
          spec.layout = {
            "text-field": layer === "pois" ? ["case", pass, ["concat","◆ ",title],
              mountain, ["concat","▲ ",title], title] : title,
            "text-size":layer === "places" ? 13 : 12, "text-padding":1
          };
          spec.paint = {"text-color":color, "text-halo-color":"#fffdf8", "text-halo-width":1.25};
          opacity = ["text-opacity"];
        }
        map.addLayer(spec);
        slot.vectorLayers.push({id, phase, paintKeys:opacity});
      }
    }
  } else if (theme && (slot.vectorTheme !== revision || settingsChanged)) {
    if (slot.vectorTheme !== revision) {
      slot.previewProperties = null;
      slot.previewSequence = -1;
    }
    slot.vectorTheme = revision;
    if (map.getLayer(themeProbeId(source))) map.setLayoutProperty(themeProbeId(source),"visibility",value.visible ? "visible" : "none");
    addThemeLayers(map,slot,source,theme,value);
    return;
  } else if (!settingsChanged) return;
  for (const layer of slot.vectorLayers || []) {
    map.setLayoutProperty(layer.id, "visibility", value?.visible ? "visible" : "none");
    for (const opacity of layer.paintKeys) map.setPaintProperty(layer.id, opacity, value?.opacity ?? 1);
  }
}

