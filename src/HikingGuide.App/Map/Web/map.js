import { TrackDisplay } from "./track-display.js";
import { KilometerMarks } from "./kilometer-marks.js";
import { MarkerDisplay } from "./marker-display.js";
import { TrackScene, trackArrowImages } from "./track-scene.js";
import { GpuContourLayer } from "./gpu-contours.js";
import {addThemeLayers,releaseThemeImages,themeImageMetrics,themeWorkMetrics,updateThemePreview} from "./theme-renderer.js";
import {themeFilterMatches} from "./theme-active-layers.js";
import { configureGeoDeskSlot } from "./geodesk-style.js";
import { configureMountedSlot, applyMountedVector, mountedLayers } from "./mounted-map-style.js";
import { configureWorldFallback, worldFallbackLayers, worldFallbackAttribution, worldOverviewSource } from "./world-fallback.js";
import { mapPanKey } from "./map-keyboard.js";
import { StartupMapLoad } from "./startup-map-load.js";
import * as maplibregl from "./vendor/maplibre-gl.mjs";
import { listen, post, setTerrainEditingLock } from "./bridge.js";
import { Terrain3DController, flatMapZoom, overviewProjection, overviewSky } from "./terrain3d.js";
import { TerrainNavigation } from "./terrain-navigation.js";
import { ZoomNavigationControl } from "./zoom-navigation.js";
import { OfflineRegionSelection } from "./offline-region.js";
import { OsmRoadLayer, roadDash } from "./osm-roads.js";
import { loadFavoriteSymbols, FavoriteMapInteraction } from "./favorites.js";
import { nearestLineFeature, trackPickProfile } from "./track-hit-test.js";

const emptyCollection = { type: "FeatureCollection", features: [] };
const pageStarted = performance.now();
let projectId = null;
let revision = 0;
let favoritesRevision = 0;
let lastFavorites = emptyCollection;
let favoriteImageReady = null;
let selected = { kind: "none", objectId: null };
let selectedTrackIds = [];
let selectedSplitSectionIds = [];
let lastMouseFrame = 0;
let suppressNextViewPersistence = false;
let lastTracks = emptyCollection;
let osmHikingRouteOrder = 0;
let localTrackPreviewOrder = 0;
let selectedLocalTrackIds = [];
let hasLocalTracks = false;
function selectLocalTracks(ids) {
  selectedLocalTrackIds = Array.isArray(ids) ? ids : [];
  const filter = ["in", ["get", "trackId"], ["literal", selectedLocalTrackIds]];
  map.setFilter("local-track-selected", filter);
  map.setFilter("local-track-selected-outline", filter);
}
let localTrackPreviewPopup = null;
let localTrackMarkers;
let localTrackMarkerMode = 3;
const localTrackMarkerLayers = ["local-track-thumbnails", "local-track-display", "local-track-preview-points"];
window.hikingGuideLocalTrackTest = () => {
  const source = map.getSource("localTrackPreview");
  return source?.serialize()?.data?.features?.length ?? 0;
};
window.hikingGuideLocalTrackTest.photos = () => ({
  images: localTrackMarkers?.images.size ?? 0,
  inFlight: localTrackMarkers?.inFlight.size ?? 0,
  failed: localTrackMarkers?.failed.size ?? 0,
  urls: localTrackMarkers?.urls.size ?? 0,
  error: localTrackMarkers?.lastError ?? lastScriptError.message,
  mode: localTrackMarkers?.mode,
  zoom: map.getZoom(),
  features: map.getSource("localTrackMarkers")?.serialize()?.data?.features ?? [],
  rendered: map.getLayer("local-track-thumbnails") ? map.queryRenderedFeatures({ layers: ["local-track-thumbnails"] }).length : 0
});
window.hikingGuideLocalTrackTest.layers = () => map.getLayersOrder();
let lastSplitSections = emptyCollection;
let lastWaypoints = emptyCollection;
let lastGuideNodes = emptyCollection;
let lastGuideSegments = emptyCollection;
let draggingMarker = null;
let dragEndedAt = 0;
let snapPickNodeId = null;
let addMarkerKind = null;
let activeMediaPopup = null;
let photoViewerMarkerId = null;
function hideLocalTrackPopup() {
  localTrackPreviewPopup?.remove();
  localTrackPreviewPopup = null;
}
function setPhotoViewerMarker(payload) {
  photoViewerMarkerId = payload.id || null;
  hideMarkerPopup();
  hideLocalTrackPopup();
  const source = map.getSource("photoViewerMarker");
  if (!photoViewerMarkerId) { source?.setData(emptyCollection); return; }
  const coordinates = [payload.longitude, payload.latitude];
  source?.setData({
    type: "FeatureCollection",
    features: [{ type: "Feature", properties: {}, geometry: { type: "Point", coordinates } }]
  });
  if (map.getLayer("photo-viewer-marker")) map.moveLayer("photo-viewer-marker");
  map.easeTo({center: coordinates, duration: 260, padding: {top:0,right:0,bottom:0,left:0}});
}
let markerDisplay;let markerHover;
function hideMarkerPopup(){activeMediaPopup?.popup.remove();activeMediaPopup=null;markerHover?.remove();markerHover=null;}
let trackEdit = null;
let trackEditContextVersion = -1;
let trackEditHandles = emptyCollection;
let trackEditRange = emptyCollection;
let routePlanning = false;
let routePoints = null;
let pointFrame = 0;

// Only thin the preview. Routing, undo and export retain all control points.
function spacedRoutePoints(features, project, gap) {
  const cells = new Map(), keep = new Set();
  function add(f, required) {
    const {x,y} = project(f.geometry.coordinates);
    const i = Math.floor(x/gap), j = Math.floor(y/gap);
    if (!required) for (let a=i-1;a<=i+1;a++) for (let b=j-1;b<=j+1;b++)
      if (cells.get(a+","+b)?.some(p => (p.x-x)**2+(p.y-y)**2 < gap*gap)) return;
    const key = i+","+j;
    if (!cells.has(key)) cells.set(key,[]);
    cells.get(key).push({x,y});
    keep.add(f);
  }
  for (const f of features) if (["Start","End"].includes(f.properties.role)) add(f,true);
  for (const f of features) if (!keep.has(f)) add(f,false);
  return features.filter(f => keep.has(f));
}
function drawRoutePoints() {
  if (!routePoints) return;
  const features = spacedRoutePoints(routePoints.features, c => map.project(c), Math.max(44, 88-2*map.getZoom()));
  map.getSource("routePreviewPoints")?.setData({...routePoints, features});
}
function setRoutePoints(data) {
  routePoints = data?.features?.length ? data : null;
  if (routePoints) drawRoutePoints();
  else map.getSource("routePreviewPoints")?.setData(emptyCollection);
}
let draggingTrackHandle = null;
const waypointRadius = ["interpolate", ["linear"], ["zoom"], 5, 1, 10, 1.5, 12, 2.5, 14, 3.5, 16, 4, 18, 5, 19, 6];
const guideRadius = ["interpolate", ["linear"], ["zoom"], 5, 1.5, 10, 2, 12, 3, 14, 4, 16, 5, 18, 7, 19, 8];
const waypointSelectedRadius = ["interpolate", ["linear"], ["zoom"], 5, 2, 10, 3, 12, 4, 14, 6, 16, 8, 18, 10, 19, 11];
const guideSelectedRadius = ["interpolate", ["linear"], ["zoom"], 5, 2.5, 10, 3.5, 12, 5, 14, 7, 16, 9, 18, 12, 19, 13];
const markerStrokeWidth = ["interpolate", ["linear"], ["zoom"], 5, 0.75, 10, 1, 14, 1.25, 19, 2];
const selectedStrokeWidth = ["interpolate", ["linear"], ["zoom"], 5, 1, 10, 1.5, 14, 2, 19, 3];

let trackScene;
let trackDisplay;
window.hikingGuideTrackDisplayTest={inspect:()=>({...trackDisplay?.inspect(),
 lines:Object.fromEntries([['ordinary','tracks-normal'],['mainGuide','tracks-active'],['selected','tracks-selected']].map(([k,id])=>[k,{width:map.getPaintProperty(id,'line-width'),opacity:map.getPaintProperty(id,'line-opacity'),color:map.getPaintProperty(id,'line-color'),dash:map.getPaintProperty(id,'line-dasharray'),filter:map.getFilter(id),endpointMinZoom:map.getLayer('track-endpoints-'+k)?.minzoom,endpointRendered:map.getLayer('track-endpoints-'+k)?map.queryRenderedFeatures({layers:['track-endpoints-'+k]}).length:0}])),
 arrowFilter:map.getFilter('track-direction-arrows'),arrowPattern:map.getLayoutProperty('track-direction-arrows','icon-image'),guideOverlay:map.getLayoutProperty('guide-segments','visibility')})};
let kilometerMarks;
function loadFavoriteSymbol(style) { return loadFavoriteSymbols(map, style); }
let terrain3D;
let terrainNavigation;
let requestedOfflineTerrain=null;
let requestedTerrainState=null;
// Isolated real-WebView2 probe. Formal contour routing stays unchanged until gate B passes.
let gpuContourProbe=null;
const gpuContourErrors=[];
let gpuRenderFrames=0,gpuLastFrame=0;const gpuFrameTimes=[];
let gpuContextLostCount=0,gpuContextRestoredCount=0;
window.hikingGuideGpuTest={
  groundPoint:(longitude,latitude)=>gpuContourProbe?.distanceAt(longitude,latitude,0),
  distance:()=>{const c=map.getCanvas(),rows=[];for(const y of [.15,.35,.55,.75,.9]){const ll=map.unproject([c.clientWidth*.5,c.clientHeight*y]),h=(map.queryTerrainElevation(ll)??0)/(map.getTerrain()?.exaggeration??1);rows.push({screenY:y,...gpuContourProbe?.distanceAt(ll.lng,ll.lat,h)});}return rows;},
  labels:()=>map.getStyle().sources['dem-contour-labels']?.data?.features||[],
  start:async config=>{if(!gpuContourProbe){gpuContourProbe=new GpuContourLayer(map,e=>gpuContourErrors.push(e));map.addLayer(gpuContourProbe,'tracks-normal');}gpuContourProbe.configure(config);ensureRasterLayerOrder();return true;},
  inspect:()=>({version:maplibregl.getVersion(),errors:gpuContourErrors,contextLost:gpuContextLostCount,contextRestored:gpuContextRestoredCount,...gpuContourProbe?.inspect()}),
  animate:camera=>{map.easeTo({...camera,duration:700});return true;},
  metrics:()=>{const times=[...gpuFrameTimes].sort((a,b)=>a-b);return{frames:gpuRenderFrames,activeFrameSamples:times.length,meanFrameMs:times.length?times.reduce((a,b)=>a+b,0)/times.length:null,p95FrameMs:times.length?times[Math.floor((times.length-1)*.95)]:null,jsHeap:performance.memory?.usedJSHeapSize??null};},
  contextLoss:()=>{const gl=map.getCanvas().getContext('webgl2'),extension=gl?.getExtension('WEBGL_lose_context');if(!extension)return false;extension.loseContext();setTimeout(()=>extension.restoreContext(),300);return true;},
  clear:()=>{if(gpuContourProbe){map.removeLayer(gpuContourProbe.id);gpuContourProbe=null;}return true;}
};

let lastScriptError={message:"",time:0};
window.addEventListener("error", event => {
  const message=event.message||"未知错误";
  if(terrain3D?.handleRenderError(message,event.error?.stack))return;
  if(message===lastScriptError.message&&Date.now()-lastScriptError.time<10000)return;
  lastScriptError={message,time:Date.now()};post("MapError",{projectId,revision,message:`JavaScript错误：${message}`});
});
window.addEventListener("unhandledrejection",event=>{if(terrain3D?.handleRenderError(event.reason?.message,event.reason?.stack))return;post("MapError",{projectId,revision,message:`JavaScript异步错误：${event.reason?.message||"未知错误"}`});});

let placeSearchMarker = null;
const map = new maplibregl.Map({
  container: "map",
  center: [113.3, 23.1],
  zoom: 5,
  minZoom: 1.5,
  attributionControl: false,
  renderWorldCopies: true,
  bearingSnap: 0,
  locale: { "NavigationControl.ZoomIn": "放大", "NavigationControl.ZoomOut": "缩小", "NavigationControl.ResetBearing": "向北" },
  style: {
    version: 8,
    projection: overviewProjection,
    sky: overviewSky,
    sources: {
      favorites: { type: "geojson", data: emptyCollection },
      tracks: { type: "geojson", data: emptyCollection, tolerance: 0, maxzoom: 22, buffer: 128 },
      osmHikingRoutePreview: { type: "geojson", data: emptyCollection },
      localTrackPreview: { type: "geojson", data: emptyCollection },
      localTrackMarkers: { type: "geojson", data: emptyCollection },
      splitSections: { type: "geojson", data: emptyCollection },
      directionArrows: { type: "geojson", data: emptyCollection },
      waypoints: { type: "geojson", data: emptyCollection },
      guideNodes: { type: "geojson", data: emptyCollection },
      guideSegments: { type: "geojson", data: emptyCollection },
      elevationHover: { type: "geojson", data: emptyCollection },
      photoViewerMarker: { type: "geojson", data: emptyCollection },
      trackEditHandles: { type: "geojson", data: emptyCollection },
      trackEditRange: { type: "geojson", data: emptyCollection }
      ,routePreviewLegs: { type: "geojson", data: emptyCollection }
      ,routePreviewPoints: { type: "geojson", data: emptyCollection }
    },
    layers: [
      { id: "background", type: "background", paint: { "background-color": "#eef1f4" } },
      { id: "photo-viewer-marker", type: "circle", source: "photoViewerMarker", paint: {
        "circle-radius": 10, "circle-color": "#ffe258", "circle-stroke-color": "#24282c", "circle-stroke-width": 2
      } },
      { id: "elevation-hover", type: "circle", source: "elevationHover", paint: { "circle-radius": 8, "circle-color": "#ff7a00", "circle-stroke-color": "#ffffff", "circle-stroke-width": 2 } },
      { id: "osm-hiking-route-outline", type: "line", source: "osmHikingRoutePreview", layout: { "line-cap": "round", "line-join": "round" }, paint: { "line-color": "#ffffff", "line-width": 7 } },
      { id: "osm-hiking-route-main", type: "line", source: "osmHikingRoutePreview", filter: ["==", ["get", "main"], true], layout: { "line-cap": "round", "line-join": "round" }, paint: { "line-color": "#8c3382", "line-width": 4 } },
      { id: "osm-hiking-route-branches", type: "line", source: "osmHikingRoutePreview", filter: ["==", ["get", "main"], false], layout: { "line-cap": "round", "line-join": "round" }, paint: { "line-color": "#74554a", "line-width": 3, "line-dasharray": [2, 1.5] } },
      { id: "local-track-preview-line", type: "line", source: "localTrackPreview", filter: ["==", ["geometry-type"], "LineString"], layout: { "line-cap": "round", "line-join": "round" }, paint: { "line-color": "#146d89", "line-width": 4 } },
      { id: "local-track-selected-outline", type: "line", source: "localTrackPreview", filter: ["==", ["get", "trackId"], ""], layout: { "line-cap": "round", "line-join": "round" }, paint: { "line-color": "#ffffff", "line-width": 1, "line-gap-width": 8 } },
      { id: "local-track-selected", type: "line", source: "localTrackPreview", filter: ["==", ["get", "trackId"], ""], layout: { "line-cap": "round", "line-join": "round" }, paint: { "line-color": "#FD9700", "line-width": 8 } },
      { id: "local-track-preview-points", type: "circle", source: "localTrackMarkers", filter: ["==", ["geometry-type"], "Point"], paint: { "circle-radius": 5, "circle-color": "#146d89", "circle-stroke-color": "#ffffff", "circle-stroke-width": 2 } },
      { id: "tracks-normal", type: "line", source: "tracks", filter: ["==", ["get", "isActive"], false], layout: { "line-cap": "round", "line-join": "round" }, paint: { "line-color": ["get", "color"], "line-width": 3, "line-opacity": .82 } },
      { id: "tracks-active", type: "line", source: "tracks", filter: ["==", ["get", "isActive"], true], layout: { "line-cap": "round", "line-join": "round" }, paint: { "line-color": ["get", "color"], "line-width": 4, "line-opacity": .94 } },
      { id: "tracks-selected", type: "line", source: "tracks", filter: ["==", ["get", "trackId"], "__none__"], layout: { "line-cap": "round", "line-join": "round" }, paint: { "line-color": "#ffcf33", "line-width": 8, "line-opacity": .9 } },
      { id: "tracks-hit", type: "line", source: "tracks", layout: { "line-cap": "round", "line-join": "round" }, paint: { "line-color": "#ffffff", "line-width": trackPickProfile.lineHitWidth, "line-opacity": .01 } },
      { id: "split-sections-selected", type: "line", source: "tracks", filter: ["==", ["get", "splitSectionId"], "__none__"], layout: { "line-cap": "round", "line-join": "round" }, paint: { "line-color": "#fff064", "line-width": 9, "line-opacity": .82 } },
      { id: "split-sections-hit", type: "line", source: "tracks", filter: ["==", ["get", "hasSplitSections"], true], layout: { "line-cap": "round", "line-join": "round" }, paint: { "line-color": "#ffffff", "line-width": 13, "line-opacity": .01 } },
      { id: "waypoints", type: "circle", source: "waypoints", paint: { "circle-radius": waypointRadius, "circle-color": "#28a745", "circle-stroke-color": "#ffffff", "circle-stroke-width": markerStrokeWidth } },
      { id: "waypoints-selected", type: "circle", source: "waypoints", filter: ["==", ["get", "waypointId"], "__none__"], paint: { "circle-radius": waypointSelectedRadius, "circle-color": "rgba(255,255,255,0)", "circle-stroke-color": "#ffcf33", "circle-stroke-width": selectedStrokeWidth } },
      { id: "waypoint-labels", type: "symbol", source: "waypoints", minzoom: 12, maxzoom: 15, layout: { "text-field": ["get", "name"], "text-size": 12, "text-offset": [0, 1.15], "text-anchor": "top", "text-allow-overlap": false }, paint: { "text-color": "#20252a", "text-halo-color": "#ffffff", "text-halo-width": 1.5 } }
      ,{ id: "waypoint-media-badges", type: "symbol", source: "waypoints", filter: ["any", [">", ["get", "mediaInternalCount"], 0], [">", ["get", "mediaExternalCount"], 0]], layout: { "text-field": "📷", "text-size": 13, "text-offset": [0.9, -0.8], "text-allow-overlap": true }, paint: { "text-halo-color": "#ffffff", "text-halo-width": 2 } }
      ,{ id: "guide-segments", type: "line", source: "tracks", filter: ["==", ["get", "guideVisible"], true], paint: { "line-color": "#e6a900", "line-width": 5, "line-opacity": .72 } }
      ,{ id: "guide-segments-selected", type: "line", source: "tracks", filter: ["==", ["get", "guideSegmentId"], "__none__"], paint: { "line-color": "#ffed72", "line-width": 9 } }
      ,{ id: "guide-nodes", type: "circle", source: "guideNodes", paint: { "circle-radius": guideRadius, "circle-color": "#ffcf33", "circle-stroke-color": "#20252a", "circle-stroke-width": markerStrokeWidth } }
      ,{ id: "guide-nodes-selected", type: "circle", source: "guideNodes", filter: ["==", ["get", "guideNodeId"], "__none__"], paint: { "circle-radius": guideSelectedRadius, "circle-color": "rgba(255,255,255,0)", "circle-stroke-color": "#ffed72", "circle-stroke-width": selectedStrokeWidth } }
      ,{ id: "guide-node-labels", type: "symbol", source: "guideNodes", minzoom: 10, maxzoom: 15, layout: { "text-field": ["concat", ["to-string", ["get", "order"]], " ", ["get", "name"]], "text-size": 12, "text-offset": [0, 1.4], "text-anchor": "top" }, paint: { "text-color": "#302000", "text-halo-color": "#ffffff", "text-halo-width": 1.5 } }
      ,{ id: "marker-label-z15", type: "symbol", source: "waypoints", minzoom: 15, filter: ["!=", ["get", "namedLabel"], ""], layout: { "text-field": ["get", "namedLabel"], "text-size": 12, "text-offset": [0, 1.4], "text-anchor": "top", "text-allow-overlap": true, "text-ignore-placement": true }, paint: { "text-color": "#20252a", "text-halo-color": "#ffffff", "text-halo-width": 1.5 } }
      ,{ id: "guide-node-label-z15", type: "symbol", source: "guideNodes", minzoom: 15, filter: ["!=", ["get", "namedLabel"], ""], layout: { "text-field": ["get", "namedLabel"], "text-size": 12, "text-offset": [0, 1.5], "text-anchor": "top", "text-allow-overlap": true, "text-ignore-placement": true }, paint: { "text-color": "#302000", "text-halo-color": "#ffffff", "text-halo-width": 1.5 } }
      ,{ id: "guide-node-media-badges", type: "symbol", source: "guideNodes", filter: ["any", [">", ["get", "mediaInternalCount"], 0], [">", ["get", "mediaExternalCount"], 0]], layout: { "text-field": "📷", "text-size": 13, "text-offset": [0.9, -0.8], "text-allow-overlap": true }, paint: { "text-halo-color": "#ffffff", "text-halo-width": 2 } }
      ,{ id: "track-direction-arrows", type: "symbol", source: "tracks", layout: {
        "symbol-placement": "line", "symbol-spacing": ["interpolate",["linear"],["zoom"],0,80,10,80,12,88,14,96,16,108,18,128,20,148,22,168],
        "icon-image": "track-chevron-dark-wide", "icon-rotation-alignment": "map", "icon-pitch-alignment": "map",
        "icon-keep-upright": false, "icon-allow-overlap": false, "icon-ignore-placement": false, "icon-padding": 8
      } }
      ,{ id: "track-edit-handles-hit", type: "circle", source: "trackEditHandles", paint: { "circle-radius": trackPickProfile.handlePixels, "circle-color": "#ffffff", "circle-opacity": .01 } }
      ,{ id: "track-edit-handles", type: "circle", source: "trackEditHandles", paint: { "circle-radius": ["case", ["get", "selected"], 8, 6], "circle-color": ["case", ["get", "selected"], "#ff7b24", "#ffffff"], "circle-stroke-color": "#1b568c", "circle-stroke-width": 2 } }
      ,{ id: "track-edit-range", type: "line", source: "trackEditRange", paint: { "line-color": "#ff6933", "line-width": 7, "line-opacity": .9 } }
      ,{ id: "route-preview-brouter", type: "line", source: "routePreviewLegs",
        filter: ["==", ["get", "mode"], "BRouter"],
        layout: { "line-cap": "round", "line-join": "round" },
        paint: { "line-color": ["get", "color"], "line-width": 5, "line-opacity": .95 } }
      ,{ id: "route-preview-gol", type: "line", source: "routePreviewLegs",
        filter: ["==", ["get", "mode"], "Gol"],
        layout: { "line-cap": "round", "line-join": "round" },
        paint: { "line-color": ["get", "color"], "line-width": 5, "line-opacity": .95 } }
      ,{ id: "route-preview-manual", type: "line", source: "routePreviewLegs",
        filter: ["==", ["get", "mode"], "Manual"],
        layout: { "line-cap": "round", "line-join": "round" },
        paint: { "line-color": ["get", "color"], "line-width": 5, "line-dasharray": [2, 1.5] } }
      ,{ id: "route-preview-visible-tracks-outline", type: "line", source: "routePreviewLegs",
        filter: ["==", ["get", "mode"], "VisibleTracks"],
        layout: { "line-cap": "round", "line-join": "round" },
        paint: { "line-color": "#fff", "line-width": 8, "line-opacity": .9 } }
      ,{ id: "route-preview-visible-tracks", type: "line", source: "routePreviewLegs",
        filter: ["==", ["get", "mode"], "VisibleTracks"],
        layout: { "line-cap": "round", "line-join": "round" },
        paint: { "line-color": ["get", "color"], "line-width": 5 } }
      ,{ id: "route-preview-points", type: "circle", source: "routePreviewPoints",
        paint: { "circle-radius": ["interpolate",["linear"],["zoom"],4,2,10,3.5,15,5.5,19,8,22,10], "circle-color": ["match", ["get", "role"],
          "Start", "#27a64c", "End", "#da3b38", "#ffcf33"],
          "circle-stroke-color": "#ffffff", "circle-stroke-width": ["interpolate",["linear"],["zoom"],5,0.75,19,2] } }
      ,{ id: "route-preview-labels", type: "symbol", source: "routePreviewPoints",
        layout: { "text-field": ["get", "label"], "text-offset": [0, 1.3],
          "text-size": 12, "text-anchor": "top" },
        paint: { "text-color": "#183450", "text-halo-color": "#ffffff", "text-halo-width": 2 } }
    ]
  }
});

for(const event of ['dragstart','rotatestart','pitchstart'])map.on(event,hideMarkerPopup);
for (const event of ["zoom","pitch","rotate","moveend"]) map.on(event, () => {
  if (routePoints && !pointFrame) pointFrame = requestAnimationFrame(() => {
    pointFrame = 0;
    drawRoutePoints();
  });
});
map.on("zoom", () => map.getContainer().classList.toggle("globe-overview", map.getZoom() < flatMapZoom));
const startupMapLoad = new StartupMapLoad(map, error => post("MapError", { message: error?.message || "加载地图图层失败" }));
map.on('render',()=>{if(!gpuContourProbe)return;const now=performance.now();if(gpuLastFrame&&now-gpuLastFrame<250){gpuFrameTimes.push(now-gpuLastFrame);if(gpuFrameTimes.length>6000)gpuFrameTimes.shift();}gpuLastFrame=now;gpuRenderFrames++;});
map.on('webglcontextlost',()=>{gpuContextLostCount++;});
map.on('webglcontextrestored',()=>{
  gpuContextRestoredCount++;
  // Style reloads during a context restore may discard custom implementations.
  // Recreate only this owned layer after the official style is ready.
  let attempts=0;const restore=()=>{
    if(!map.isStyleLoaded()){if(attempts++<40)setTimeout(restore,100);return;}
    if(map.getLayer('dem-gpu-contours'))map.removeLayer('dem-gpu-contours');gpuContourProbe=null;
    if(requestedOfflineTerrain)setOfflineTerrain(requestedOfflineTerrain);
  };queueMicrotask(restore);
});
window.hikingGuideStartupTest = { inspect: () => startupMapLoad.inspect() };
terrain3D=new Terrain3DController(map,post,enabled=>{setTerrainEditingLock(enabled);terrainNavigation?.setEnabled(enabled);},()=>{suppressNextViewPersistence=true;},ready=>{
  if(ready&&requestedOfflineTerrain)setOfflineTerrain(requestedOfflineTerrain);
});
terrainNavigation=new TerrainNavigation(map);
const osmRoads=new OsmRoadLayer(map,post);
function setPlanningCursor(){map.getContainer().classList.toggle("route-planning",routePlanning);}
let stationaryCamera;
function roadBucketCoverage(){
  const manager=map.style.tileManagers['osm-road-source'],zoom=map.getZoom(),rows=[];if(!manager)return rows;
  const styles=(osmRoads.config.styles||[]).filter(s=>s.enabled&&zoom>=Math.max(osmRoads.config.minZoom,s.minZoom)&&zoom<s.maxZoom+1&&s.color.toLowerCase()==='#000000'&&s.dashArray);
  const match=(props,c)=>c.key.split('|').some(k=>c.values.split('|').some(v=>v==='~'?!(k in props):v==='*'?k in props:props[k]===v));
  for(const coord of manager.getVisibleCoordinates()){
    const tile=manager.getTile(coord),layer=tile?.latestFeatureIndex?.loadVTLayers()?.roads;if(!layer)continue;
    const props=Array.from({length:layer.length},(_,i)=>layer.feature(i).properties);
    for(const s of styles){if(!props.some(p=>s.conditions.every(c=>match(p,c))))continue;const id=`osm-road-${s.id}-core`;rows.push({tile:coord.key,z:coord.overscaledZ,style:s.id,min:s.minZoom,max:s.maxZoom,bucket:!!tile.getBucket(map.style._layers[id])});}
  }return rows;
}
window.hikingGuideStationaryTest={
  inspect:()=>({camera:terrain3D.camera(),roads:osmRoads.inspect(),coverage:roadBucketCoverage(),tiles:map.style.tileManagers['osm-road-source']?._inViewTiles.getAllTiles().map(t=>({key:t.tileID.key,state:t.state})),coords:map.style.tileManagers['osm-road-source']?.getVisibleCoordinates().map(c=>c.key),rtt:map.terrain?.tileManager.getRenderableTiles().map(t=>({key:t.tileID.key,roads:t.rttFingerprint['osm-road-source']}))}),
  redraw:()=>{map.terrain.tileManager.releaseAllRTT();map.triggerRepaint();},
  cover:()=>{map.style.tileManagers['osm-road-source'].update(map.painter.transform,map.terrain);map.triggerRepaint();},
  nudge:()=>{stationaryCamera=terrain3D.camera();map.jumpTo({...stationaryCamera,center:[stationaryCamera.center[0]+.001,stationaryCamera.center[1]+.001]});},
  restore:()=>map.jumpTo(stationaryCamera)
};
window.hikingGuideOsmRoadTest={inspect:()=>({...osmRoads.inspect(),atlas:{rows:map.style.lineAtlas.nextRow,height:map.style.lineAtlas.height,patterns:Object.keys(map.style.lineAtlas.dashEntry).length}}),configure:v=>osmRoads.configure(v),sample:type=>osmRoads.sample(type),
  warmDashes:()=>{let missing=0;for(const s of osmRoads.config.styles||[]){const p=roadDash(s.dashArray,s.width,s.scaleMode,s.lineCap);if(!p)continue;for(const d of p[0]==="step"?p.filter(v=>Array.isArray(v)&&v[0]==="literal").map(v=>v[1]):[p])if(!map.style.lineAtlas.getDash(d,s.lineCap==="round"))missing++;}map.triggerRepaint();return{missing,rows:map.style.lineAtlas.nextRow,height:map.style.lineAtlas.height};}};
window.hikingGuide3DTest={inspect:()=>({...terrain3D.inspect(),labelCount:gpuContourProbe?.labelCount||0}),camera:(pitch=55,bearing=0)=>{suppressNextViewPersistence=true;map.jumpTo({pitch,bearing});},
  at:(coordinate,zoom=15)=>{suppressNextViewPersistence=true;map.jumpTo({center:coordinate,zoom});},
  surface:(lng,lat)=>{const p=map.project([lng,lat]);const ll=map.unproject(p);return {x:p.x,y:p.y,longitude:ll.lng,latitude:ll.lat};},
  layers:()=>map.getStyle().layers.map(l=>({id:l.id,type:l.type,source:l.source})),
  postEdit:(type)=>post(type,{projectId,revision,latitude:24.42,longitude:113.32}),
  fail:()=>terrain3D.fail("当前3D地形DEM未连接，地图已切回2D。")};
let offlineTerrainBefore=null;
const offlineSelection=new OfflineRegionSelection(map,post,()=>{offlineTerrainBefore={...terrain3D.state};favoriteInteraction.closeHover();terrain3D.update({...terrain3D.state,enabled:false});},()=>{if(offlineTerrainBefore)terrain3D.update(offlineTerrainBefore);offlineTerrainBefore=null;suppressNextViewPersistence=true;});
window.hikingGuideOfflineTest={begin:()=>offlineSelection.begin(),click:(lon,lat)=>map.fire("click",{lngLat:{lng:lon,lat},point:map.project([lon,lat]),originalEvent:{button:0,target:map.getCanvas()}}),add:(x,y)=>offlineSelection.add(x,y),finish:()=>offlineSelection.finish(),cancel:()=>offlineSelection.cancel(),inspect:()=>({active:offlineSelection.active,points:offlineSelection.points})};
const favoriteInteraction = new FavoriteMapInteraction(map, post, () => favoritesRevision,
  () => lastFavorites, data => { lastFavorites = data; });
function lineHit(point, layers = ["tracks-hit"], tolerance = trackEdit ? trackPickProfile.editPixels : trackPickProfile.normalPixels, trackId = null) {
  const box = [[point.x - tolerance, point.y - tolerance], [point.x + tolerance, point.y + tolerance]];
  const features = map.queryRenderedFeatures(box, { layers }).filter(f => !trackId || f.properties?.trackId === trackId);
  const center = map.getCenter().lng;
  return nearestLineFeature(features, point, coordinate => {
    const longitude = coordinate[0] + 360 * Math.round((center - coordinate[0]) / 360);
    return map.project([longitude, coordinate[1]]);
  }, tolerance, trackEdit?.trackId);
}
function localTrackHit(event, projectHit) {
  if (trackEdit || snapPickNodeId || addMarkerKind || !hasLocalTracks) return null;
  if (projectHit && trackDisplay?.topTrackLayer !== "local") return null;
  return lineHit(event.point, ["local-track-selected", "local-track-preview-line"]);
}
function postLocalTrackHit(type, event, hit) {
  const id = hit?.properties?.trackId;
  if (!id) return false;
  trackDisplay?.prioritize("local");
  selectLocalTracks([id]);
  if (type === "LocalTrackClicked") post("TrackSelectionCleared", { projectId, revision });
  if (event.originalEvent) event.originalEvent.__hgTrackHit = true;
  post(type, { trackId: id, requestId: localTrackPreviewOrder, screenX: event.point.x, screenY: event.point.y });
  return true;
}
window.hikingGuideLocalTrackTest.inspect = () => ({
  lines: map.getSource("localTrackPreview")?.serialize()?.data?.features ?? [],
  selected: selectedLocalTrackIds,
  color: map.getPaintProperty("local-track-preview-line", "line-color"),
  markerMode: localTrackMarkers?.mode
});
window.hikingGuideLocalTrackTest.hit = (id, right = false) => {
  const feature = window.hikingGuideLocalTrackTest.inspect().lines.find(f => f.properties.trackId === id);
  const coordinates = feature?.geometry.coordinates;
  if (!coordinates?.length) return false;
  const i = Math.floor((coordinates.length - 1) / 2), a = coordinates[i], b = coordinates[i + 1];
  const lngLat = maplibregl.LngLat.convert([(a[0]+b[0])/2,(a[1]+b[1])/2]);
  map.fire(right ? "contextmenu" : "click", { point: map.project(lngLat), lngLat, preventDefault() {}, originalEvent: { target: map.getCanvas() } });
  return true;
};
window.hikingGuideT10Test = {
  inspect: () => ({ projectId, revision, edit: trackEdit, handleIds: trackEditHandles.features.map(f => f.properties.pointId),
    selectedTrackIds, selectedSectionFilter: map.getFilter("split-sections-selected"), selectedTrackFilter: map.getFilter("tracks-selected"),
    camera: { longitude: map.getCenter().lng, latitude: map.getCenter().lat, zoom: map.getZoom(), bearing: map.getBearing(), pitch: map.getPitch() },
    panEnabled: map.dragPan.isEnabled(), dragging: draggingTrackHandle !== null, trackIds: lastTracks.features.map(f => f.properties.trackId),
    waypointIds: lastWaypoints.features.map(f => f.properties.waypointId), guideNodeIds: lastGuideNodes.features.map(f => f.properties.guideNodeId) }),
  routePreview: () => ({ legs: map.getStyle().sources.routePreviewLegs.data.features.map(f => f.properties),
    rendered: map.queryRenderedFeatures({ layers: ["route-preview-gol", "route-preview-brouter", "route-preview-manual", "route-preview-visible-tracks"]
      .filter(id => map.getLayer(id)) }).map(f => ({ layer: f.layer.id, mode: f.properties.mode, color: f.properties.color })) }),
  point: (id, index = 0) => { const f = lastTracks.features.find(f => f.properties.trackId === id); const c = f?.geometry.coordinates[0]?.[index]; return c ? map.project(c) : null; },
  location: (id, fraction = .4) => { const feature = lastTracks.features.find(f => f.properties.trackId === id) || lastSplitSections.features.find(f => f.properties.splitSectionId === id); const part = feature?.geometry.coordinates[0]; if (!part?.length) return null; const value = (part.length - 1) * fraction, i = Math.floor(value), a = part[i], b = part[Math.min(i + 1, part.length - 1)], t = value - i; return map.project([a[0] + (b[0]-a[0])*t,a[1]+(b[1]-a[1])*t]); },
  handle: id => { const f = trackEditHandles.features.find(f => f.properties.pointId === id); return f ? map.project(f.geometry.coordinates) : null; },
  center: (id, zoom = 16) => { const f = lastTracks.features.find(f => f.properties.trackId === id); const part = f?.geometry.coordinates[0]; if (part?.length) map.jumpTo({ center: part[Math.floor(part.length / 2)], zoom }); }
};
window.hikingGuideOsmRoutesTest = {
  features: () => map.getStyle().sources.osmHikingRoutePreview?.data?.features || [],
  rendered: () => map.queryRenderedFeatures({ layers: ["osm-hiking-route-main", "osm-hiking-route-branches"] }).length
};
window.hikingGuideFavoriteTest = {
  inspect: () => ({ selectedId: favoriteInteraction.selectedId, popupCount: document.querySelectorAll(".favorite-map-card").length,
    lng: map.getCenter().lng, lat: map.getCenter().lat,
    lastPointer: favoriteInteraction.lastPointer, moving: map.isMoving(), hover: favoriteInteraction.hover,
    cssWidth: map.getCanvas().clientWidth, cssHeight: map.getCanvas().clientHeight,
    hitId: favoriteInteraction.lastPointer ? favoriteInteraction.hit(favoriteInteraction.lastPointer)?.properties?.favoriteId || null : null,
    lastClose: favoriteInteraction.lastMapClose, lastHoverUnblock: favoriteInteraction.lastHoverUnblock, blockedPoint: favoriteInteraction.hoverBlockedPoint, zoom: map.getZoom(), pending: favoriteInteraction.pending, sequence: favoriteInteraction.sequence,
    hoverId: favoriteInteraction.hover?.id || null, dragActive: favoriteInteraction.drag?.active === true,
    panEnabled: map.dragPan.isEnabled(), labels: lastFavorites.features.filter(f => f.properties.labelImage).length,
    labelImages: lastFavorites.features.filter(f => f.properties.labelImage && map.hasImage(f.properties.labelImage)).length,
    goldImage: map.hasImage("favorite-gold-star"), glowLayer: !!map.getLayer("favorites-selected-glow-layer"),
    goldIds: lastFavorites.features.filter(f => f.properties.favoriteId === favoriteInteraction.selectedId).map(f => f.properties.favoriteId),
    coordinates: lastFavorites.features.map(f => ({ id: f.properties.favoriteId, coordinate: f.geometry.coordinates })),
    anchor: map.getLayoutProperty("favorites-label-layer", "icon-anchor"), overlap: map.getLayoutProperty("favorites-label-layer", "icon-allow-overlap"),
    names: lastFavorites.features.map(f => f.properties.name),
    popupText: document.querySelector(".favorite-map-card")?.textContent || "",
    layerVisibility: ["favorites-symbol-layer", "favorites-selected-symbol-layer", "favorites-selected-glow-layer", "favorites-label-layer"].map(l => map.getLayoutProperty(l, "visibility")) }),
  point: id => { const f = lastFavorites.features.find(f => f.properties.favoriteId === id); return f ? map.project(f.geometry.coordinates) : null; },
  center: (id, zoom = 16) => { const f = lastFavorites.features.find(f => f.properties.favoriteId === id); if (f) map.jumpTo({ center: f.geometry.coordinates, zoom }); },
  popupPoint: () => { const r = document.querySelector(".favorite-map-card")?.getBoundingClientRect(); return r ? { x: r.left + Math.min(50, r.width / 2), y: r.top + Math.min(15, r.height / 2) } : null; },
  popupImage: () => document.querySelector(".favorite-map-card img")?.complete === true,
  zoom: () => map.setZoom(map.getZoom() + 0.25),
  pan: () => map.panBy([40, 0], { duration: 50 })
};
map.addControl(new ZoomNavigationControl(maplibregl.NavigationControl), "bottom-right");
map.addControl(terrainNavigation, "bottom-right");

window.hikingGuideKilometerTest={features:()=>map.getStyle().sources["kilometer-marks"]?.data?.features||[],rendered:()=>map.getLayer("kilometer-marks")?map.queryRenderedFeatures({layers:["kilometer-marks"]}).length:0,fit:()=>{const f=window.hikingGuideKilometerTest.features();if(f.length){const c=f.map(x=>x.geometry.coordinates);map.fitBounds([[Math.min(...c.map(x=>x[0])),Math.min(...c.map(x=>x[1]))],[Math.max(...c.map(x=>x[0])),Math.max(...c.map(x=>x[1]))]],{padding:70,duration:0,maxZoom:16});}}};
map.on("load", () => {
  document.getElementById("loading").classList.add("hidden");
  post("MapReady", { durationMs: performance.now() - pageStarted });
});

map.on("moveend", () => {
  postTerrainViewport();
  const center = map.getCenter();
  if (startupMapLoad.waiting && requestedTerrainState?.enabled && requestedTerrainState.camera) {
    // 底图预览暂用俯视，不能把这个临时俯仰写回用户的3D视角。
    // 如用户先平移/缩放，恢复3D时沿用新的中心与层级，不跳回旧位置。
    requestedTerrainState = { ...requestedTerrainState, camera: { ...requestedTerrainState.camera,
      longitude: center.lng, latitude: center.lat, zoom: map.getZoom(), bearing: map.getBearing() } };
    return;
  }
  post("ViewChanged", {
    projectId, revision,
    latitude: center.lat, longitude: center.lng,
    zoom: map.getZoom(), bearing: map.getBearing(), pitch: map.getPitch(),
    message: suppressNextViewPersistence ? "programmatic" : null
  });
  suppressNextViewPersistence = false;
});

map.on("mousemove", event => {
  if(offlineSelection.active)return;
  if (draggingTrackHandle) {
    const feature = trackEditHandles.features?.find(item => item.properties?.pointId === draggingTrackHandle.pointId);
    if (feature) {
      feature.geometry.coordinates = [event.lngLat.lng, event.lngLat.lat];
      map.getSource("trackEditHandles")?.setData(trackEditHandles);
    }
    return;
  }
  if (draggingMarker) {
    const { sourceId, property, id } = draggingMarker;
    const collection = sourceId === "waypoints" ? lastWaypoints : lastGuideNodes;
    const feature = collection.features?.find(item => item.properties?.[property] === id);
    if (feature) {
      feature.geometry.coordinates = [event.lngLat.lng, event.lngLat.lat];
      map.getSource(sourceId)?.setData(collection);
    }
    return;
  }
  const now = performance.now();
  if (now - lastMouseFrame < 50) return;
  lastMouseFrame = now;
  if (!routePlanning && !addMarkerKind && !snapPickNodeId)
    map.getCanvas().style.cursor = map.queryRenderedFeatures(event.point, { layers: ["track-edit-handles-hit", "tracks-hit"] }).length ? (trackEdit ? "pointer" : "default") : "";
  post("MouseMoved", { projectId, revision, latitude: event.lngLat.lat, longitude: event.lngLat.lng, zoom: map.getZoom() });
});
map.getCanvas().addEventListener("mouseleave", () => post("MouseLeft", { projectId, revision }));
const mapCanvas=map.getCanvas();
mapCanvas.tabIndex=0;
const editable=target=>!!target?.closest?.('input,textarea,select,[contenteditable]:not([contenteditable="false"]),[role="textbox"]');
map.getContainer().addEventListener("pointerdown",event=>{if(event.target===mapCanvas){mapCanvas.focus({preventScroll:true});post("MapKeyboardFocus",{active:true});}},true);
document.addEventListener("focusin",event=>post("MapKeyboardFocus",{active:map.getContainer().contains(event.target)&&!editable(event.target)}),true);
window.hikingGuidePanKey=key=>{if(editable(document.activeElement)||draggingTrackHandle||draggingMarker)return false;const offset=mapPanKey({code:key,key});if(!offset)return false;map.panBy(offset,{duration:0});return true;};
map.getContainer().addEventListener("keydown", event => {
  if(event.key === "Delete" && !editable(event.target) && !event.ctrlKey && !event.shiftKey && !event.altKey){
    event.preventDefault();event.stopPropagation();
    if(trackDisplay?.topTrackLayer==="local"&&selectedLocalTrackIds.length>0)return;
    if(!event.repeat&&!draggingTrackHandle&&!draggingMarker)post("DeleteSelectionRequested",{projectId,revision});
    return;
  }
  const offset=mapPanKey(event);
  if(offset&&!draggingTrackHandle&&!draggingMarker){event.preventDefault();event.stopPropagation();map.panBy(offset,{duration:0});return;}
  if (event.key === "Escape") {
    addMarkerKind = null; snapPickNodeId = null; map.getCanvas().style.cursor = "";
    if (draggingTrackHandle) {
      const feature = trackEditHandles.features?.find(item => item.properties?.pointId === draggingTrackHandle.pointId);
      if (feature) feature.geometry.coordinates = draggingTrackHandle.start;
      map.getSource("trackEditHandles")?.setData(trackEditHandles);
      draggingTrackHandle = null; map.dragPan.enable();
    }
    if (trackEdit) {
      const context = { ...trackEdit };
      trackEditRange = emptyCollection;
      map.getSource("trackEditRange")?.setData(emptyCollection);
      post("TrackEditPreviewCancelled", { projectId, revision, ...context });
    }
  }
}, true);
function clearLocalTrackSelection() {
  if (selectedLocalTrackIds.length > 0)
    post("LocalTrackSelectionCleared", { requestId: localTrackPreviewOrder });
}
function showLocalMarkerPopup(point, coordinates) {
  hideMarkerPopup();
  const content = document.createElement("div");
  const info = point.properties || {};
  let links = [];
  try { links = JSON.parse(info.links || "[]"); } catch {}
  for (const text of [info.name, point.geometry.coordinates.join(", "), info.elevation == null ? "" : `海拔 ${info.elevation} m`, info.description, ...links]) {
    if (!text) continue;
    const line = document.createElement("div");
    line.style.whiteSpace = "pre-wrap";
    line.style.overflowWrap = "anywhere";
    line.textContent = String(text);
    content.appendChild(line);
  }
  if (info.mediaInternalCount > 0 || info.mediaExternalCount > 0) {
    const open = document.createElement("button");
    open.textContent = "查看标注图片";
    open.onclick = () => {
      hideLocalTrackPopup();
      post("LocalTrackPhotosOpened", { waypointId: info.waypointId, requestId: localTrackPreviewOrder });
    };
    content.appendChild(open);
  }
  localTrackPreviewPopup?.remove();
  localTrackPreviewPopup = new maplibregl.Popup({ focusAfterOpen:false, maxWidth: "320px" }).setLngLat(coordinates).setDOMContent(content).addTo(map);
  trackPopup(localTrackPreviewPopup, "local:" + point.properties.waypointId);
}
map.on("click", event => {
  if (!photoViewerMarkerId && map.getLayer("local-track-preview-points") && !routePlanning && !trackEdit && !offlineSelection.active) {
    const point = map.queryRenderedFeatures(event.point, { layers: localTrackMarkerLayers.filter(id => map.getLayer(id)) })[0];
    if (point) {
      if (event.originalEvent) event.originalEvent.localTrackMarkerHit = true;
      showLocalMarkerPopup(point, event.lngLat);
      return;
    }
  }
  placeSearchMarker?.remove();
  placeSearchMarker = null;
  if (themeEditorActive) {selectThemeFeature(event.point);return;}
  if(offlineSelection.active)return;
  const projectMarkerHit = map.queryRenderedFeatures(event.point, {layers:
    ["guide-nodes","guide-nodes-selected","guide-node-labels","guide-node-media-badges","guide-display","guide-thumbnails",
     "waypoints","waypoints-selected","waypoint-labels","waypoint-media-badges","waypoint-display","waypoint-thumbnails"].filter(id=>map.getLayer(id))
  }).length > 0;
  if (!projectMarkerHit && !lineHit(event.point) && performance.now()-dragEndedAt>=180) post("TrackSelectionCleared", {projectId,revision});
  if (event.originalEvent?.target?.closest?.(".favorite-map-popup")) return;
  if (map.getLayer("favorites-symbol-layer")) {
    const favorite = favoriteInteraction.hit(event.point);
    if (favorite) {
      event.originalEvent.favoriteHit = true;
      post("TrackSelectionCleared", {projectId,revision});
      clearLocalTrackSelection();
      favoriteInteraction.clicked(favorite);
      return;
    }
  }
  if (routePlanning) {
    post("RoutePlanningPointPicked", { projectId, revision,
      latitude: event.lngLat.lat, longitude: event.lngLat.lng });
    return;
  }
  if (addMarkerKind) {
    post("MarkerAddLocationPicked", { projectId, revision, latitude: event.lngLat.lat,
      longitude: event.lngLat.lng, message: addMarkerKind });
    addMarkerKind = null;
    map.getCanvas().style.cursor = "";
    return;
  }
  if(trackEdit && event.originalEvent?.ctrlKey && performance.now()-dragEndedAt>=180){
    const handle=map.queryRenderedFeatures(event.point,{layers:["track-edit-handles-hit"]})[0];
    if(handle?.properties?.pointId){post("TrackEditPointClicked",{projectId,revision,...trackEdit,
      trackPointId:handle.properties.pointId,ctrlKey:true,zoom:map.getZoom()});return;}
  }
  if (projectMarkerHit) return;
  if (performance.now() - dragEndedAt < 180) return;
  const track = lineHit(event.point);
  if (postLocalTrackHit("LocalTrackClicked", event, localTrackHit(event, track))) return;
  clearLocalTrackSelection();
  if (!track?.properties?.trackId) {
    return;
  }
  if (event.originalEvent) event.originalEvent.__hgTrackHit = true;
  if (snapPickNodeId) {
    post("TrackSnapLocationPicked", { projectId, revision, guideNodeId: snapPickNodeId,
      latitude: event.lngLat.lat, longitude: event.lngLat.lng });
    snapPickNodeId = null; map.getCanvas().style.cursor = ""; return;
  }
  trackDisplay?.prioritize("project");
  // Alt 可选择分段所属整轨；Ctrl 负责加选/取消，二者可组合。
  const section = event.originalEvent?.altKey ? null : lineHit(event.point, ["split-sections-hit"], trackEdit ? trackPickProfile.editPixels : trackPickProfile.normalPixels, track.properties.trackId);
  // 普通模式保留攻略分段点选；编辑模式才将同一条线交给原始轨迹点编辑。
  const guide = !trackEdit && !event.originalEvent?.ctrlKey && !event.originalEvent?.altKey && map.queryRenderedFeatures(event.point, { layers: ["guide-segments-selected", "guide-segments"] })
    .find(f => f.properties?.trackId === track.properties.trackId && f.properties?.guideSegmentId);
  if (guide) {
    post("GuideSegmentClicked", { projectId, revision, guideSegmentId: guide.properties.guideSegmentId });
    return;
  }
  if (trackEdit) {
    post("TrackEditLineClicked", { projectId, revision, ...trackEdit, trackId: track.properties.trackId,
      geometryRevision: track.properties.geometryRevision, splitSectionId: section?.properties?.splitSectionId || null,
      ctrlKey: event.originalEvent?.ctrlKey === true,
      latitude: event.lngLat.lat, longitude: event.lngLat.lng, zoom: map.getZoom() });
  } else if (section?.properties?.splitSectionId) {
    post("SplitSectionClicked", { projectId, revision, trackId: track.properties.trackId,
      splitSectionId: section.properties.splitSectionId, geometryRevision: track.properties.geometryRevision,
      ctrlKey: event.originalEvent?.ctrlKey === true });
  } else post("TrackClicked", { projectId, revision, trackId: track.properties.trackId,
    ctrlKey: event.originalEvent?.ctrlKey === true });
});
map.on("contextmenu", event => {
  if (themeEditorActive) return;
  if(offlineSelection.active)return;
  event.preventDefault();
  if (terrainNavigation.suppressContext()) return;
  if(routePlanning){post("RoutePlanningUndoRequested",{projectId,revision});return;}
  if (event.originalEvent?.target?.closest?.(".favorite-map-popup")) return;
  if (map.getLayer("favorites-symbol-layer")) {
    const favorite = favoriteInteraction.hit(event.point);
    if (favorite) {
      favoriteInteraction.closeHover(); favoriteInteraction.select(favorite.properties.favoriteId);
      post("FavoriteRightClicked", { revision: favoritesRevision, favoriteId: favorite.properties.favoriteId,
        latitude: event.lngLat.lat, longitude: event.lngLat.lng, screenX: event.point.x, screenY: event.point.y });
      return;
    }
  }
  const markerLayers = ["waypoint-display","waypoint-thumbnails","guide-display","guide-thumbnails","guide-node-media-badges", "guide-node-label-z15", "guide-node-labels", "guide-nodes-selected", "guide-nodes",
    "waypoint-media-badges", "marker-label-z15", "waypoint-labels", "waypoints-selected", "waypoints"];
  const marker = map.queryRenderedFeatures(event.point, { layers: markerLayers.filter(id=>map.getLayer(id)) })
    .find(feature => feature.properties?.guideNodeId || feature.properties?.waypointId);
  if (marker) {
    post("MarkerRightClicked", { projectId, revision,
      guideNodeId: marker.properties?.guideNodeId || null,
      waypointId: marker.properties?.waypointId || null,
      latitude: event.lngLat.lat, longitude: event.lngLat.lng,
      screenX: event.point.x, screenY: event.point.y });
    return;
  }
  const track = lineHit(event.point);
  if (postLocalTrackHit("LocalTrackContextMenuRequested", event, localTrackHit(event, track))) return;
  const section = track && !event.originalEvent?.altKey && lineHit(event.point, ["split-sections-hit"], trackEdit ? trackPickProfile.editPixels : trackPickProfile.normalPixels, track.properties.trackId);
  if (section?.properties?.splitSectionId) {
    post("SplitSectionContextMenuRequested", { projectId, revision,
      trackId: section.properties.trackId, splitSectionId: section.properties.splitSectionId,
      geometryRevision: section.properties.geometryRevision,
      editSessionId: trackEdit?.editSessionId || null,
      latitude: event.lngLat.lat, longitude: event.lngLat.lng,
      zoom: map.getZoom(),
      screenX: event.point.x, screenY: event.point.y });
    return;
  }
  if (track?.properties?.trackId) {
    post("TrackContextMenuRequested", { projectId, revision, trackId: track.properties.trackId,
      geometryRevision: track.properties.geometryRevision,
      editSessionId: trackEdit?.editSessionId || null,
      latitude: event.lngLat.lat, longitude: event.lngLat.lng,
      zoom: map.getZoom(),
      screenX: event.point.x, screenY: event.point.y });
    return;
  }
  post("MapRightClicked", { projectId, revision, latitude: event.lngLat.lat, longitude: event.lngLat.lng, screenX: event.point.x, screenY: event.point.y });
});

function startMarkerDrag(layer, sourceId, property, resultType) {
  map.on("mousedown", layer, event => {
  if(offlineSelection.active)return;
    if (event.originalEvent?.button !== 0) return;
    if(map.getTerrain()){post("TerrainEditBlocked");return;}
    if (trackEdit || event.originalEvent?.ctrlKey) return;
    if (favoriteInteraction.hit(event.point)) return;
    const id = event.features?.[0]?.properties?.[property];
    if (!id) return;
    event.preventDefault();
    draggingMarker = { sourceId, property, id, resultType, start: [event.lngLat.lng, event.lngLat.lat] };
    map.dragPan.disable();
  });
}
startMarkerDrag("waypoints", "waypoints", "waypointId", "WaypointDragEnded");
startMarkerDrag("guide-nodes", "guideNodes", "guideNodeId", "GuideNodeDragEnded");
map.on("mousedown", "track-edit-handles-hit", event => {
  if(offlineSelection.active)return;
  if (event.originalEvent?.button !== 0) return;
  if(map.getTerrain()){post("TerrainEditBlocked");return;}
  if (!trackEdit) return;
  if (favoriteInteraction.hit(event.point)) return;
  if (event.originalEvent?.ctrlKey) { event.preventDefault(); return; }
  if (event.originalEvent?.button !== 0) return;
  const pointId = event.features?.[0]?.properties?.pointId;
  if (!pointId) return;
  event.preventDefault();
  draggingTrackHandle = { pointId, start: [...event.features[0].geometry.coordinates],
    context: { ...trackEdit } };
  map.dragPan.disable();
});
map.on("mouseup", event => {
  if(offlineSelection.active)return;
  if (draggingTrackHandle) {
    const { pointId, start, context } = draggingTrackHandle;
    draggingTrackHandle = null; map.dragPan.enable();
    if (!trackEdit || trackEdit.editSessionId !== context.editSessionId) return;
    if (Math.abs(start[0] - event.lngLat.lng) < 1e-10 &&
        Math.abs(start[1] - event.lngLat.lat) < 1e-10) {
      dragEndedAt = performance.now();
      post("TrackEditPointClicked",{projectId,revision,...context,trackPointId:pointId,
        latitude:start[1],longitude:start[0],zoom:map.getZoom(),ctrlKey:event.originalEvent?.ctrlKey===true});
      return;
    }
    dragEndedAt = performance.now();
    post("TrackPointDragEnded", { projectId, revision, ...context, trackPointId: pointId,
      latitude: event.lngLat.lat, longitude: event.lngLat.lng });
    return;
  }
  if (!draggingMarker) return;
  const { property, id, resultType, start } = draggingMarker;
  draggingMarker = null;
  map.dragPan.enable();
  if (Math.abs(start[0] - event.lngLat.lng) < 1e-10 && Math.abs(start[1] - event.lngLat.lat) < 1e-10) return;
  dragEndedAt = performance.now();
  post(resultType, { projectId, revision, [property]: id, latitude: event.lngLat.lat, longitude: event.lngLat.lng });
});

function showMediaPopup(feature, coordinates, id, kind) {
  if (photoViewerMarkerId) return;
  markerHover?.remove();markerHover=null;
  const props = feature?.properties || {};
  const internalCount = Number(props.mediaInternalCount || 0);
  const externalCount = Number(props.mediaExternalCount || 0);
  hideLocalTrackPopup();
  hideMarkerPopup();
  if (internalCount + externalCount === 0) {
    const label = document.createElement("div");
    label.textContent = [props.namedLabel || props.name || "未命名标注", props.description].filter(Boolean).join("\n");
    label.style.cssText = "white-space:pre-wrap;max-height:240px;overflow:auto";
    markerHover = new maplibregl.Popup({focusAfterOpen:false,maxWidth:"360px"}).setLngLat(coordinates).setDOMContent(label).addTo(map);
    trackPopup(markerHover, kind + ":" + id);
    return;
  }
  const root = document.createElement("div");root.style.cssText=`width:260px;max-width:calc(100vw - 80px);max-height:${Math.max(180,map.getCanvas().clientHeight*.85)}px;overflow:hidden;display:flex;flex-direction:column`;
  const title = document.createElement("strong");
  title.textContent = props.name || "未命名标注";
  root.append(title);
  const summary = document.createElement("p");
  summary.textContent = `${internalCount} 张项目图片 · ${externalCount} 张网络图片`;summary.style.cssText="margin:6px 0;flex-shrink:0";
  root.append(summary);
  if (externalCount > 0) {
    const host = document.createElement("p");
    host.textContent = `网络图片：${props.mediaHost || "未知来源"}`;host.style.cssText="margin:4px 0;flex-shrink:0";
    root.append(host);
  }
  const description=document.createElement("p");description.textContent=props.description||"";description.style.cssText="white-space:pre-wrap;max-height:70px;overflow:auto;margin:4px 0;flex-shrink:1";if(description.textContent)root.append(description);
  const thumbnail = document.createElement("div");thumbnail.style.cssText=`height:${Math.min(160,map.getCanvas().clientHeight*.28)}px;min-height:80px;flex-shrink:1;display:flex;align-items:center;justify-content:center;overflow:hidden`;
  thumbnail.textContent = "正在准备图片缩略图……";
  root.append(thumbnail);
  const button = document.createElement("button");
  button.type = "button";button.style.cssText="align-self:flex-start;flex-shrink:0;margin-top:8px";
  button.textContent = internalCount > 0 ? "查看图片" : "下载并查看";
  button.addEventListener("click", () => {
    hideMarkerPopup();
    post("MediaOpenRequested", {
      projectId, revision, ...(kind === "guide" ? { guideNodeId: id } : { waypointId: id })
    });
  });
  root.append(button);
  const popup = new maplibregl.Popup({ focusAfterOpen:false,closeButton: true,maxWidth:"300px" }).setLngLat(coordinates).setDOMContent(root).addTo(map);
  activeMediaPopup?.popup.remove();
  activeMediaPopup = { popup, markerId: id, thumbnail };
  const requestThumbnail=()=>post("MediaThumbnailRequested", { projectId, revision, requestId: 1,
    ...(kind === "guide" ? { guideNodeId: id } : { waypointId: id }) });
  const existing=markerDisplay?.urls.get(id);
  if(existing){
    const img=document.createElement("img");img.src=existing;
    img.style.cssText="width:100%;max-width:240px;height:100%;object-fit:contain";
    img.addEventListener("error",()=>{if(activeMediaPopup?.popup===popup)requestThumbnail();},{once:true});
    thumbnail.replaceChildren(img);
  }else if(!markerDisplay?.inFlight.has(id))requestThumbnail();
  trackPopup(popup, kind + ":" + id);
  popup.on("close", () => { if (activeMediaPopup?.popup === popup) activeMediaPopup = null; });
}
for (const layer of ["waypoints", "waypoints-selected", "waypoint-labels", "waypoint-media-badges","waypoint-display","waypoint-thumbnails"]) {
  map.on("click", layer, event => {
  if(offlineSelection.active)return;
    if (routePlanning || photoViewerMarkerId || event.originalEvent?.favoriteHit || event.originalEvent?.localTrackMarkerHit) return;
    if (addMarkerKind) return;
    if (performance.now() - dragEndedAt < 180) return;
    const id = event.features?.[0]?.properties?.waypointId;
    if (id) {
      if(event.originalEvent?.hgProjectMarkerHandled)return;
      if(event.originalEvent)event.originalEvent.hgProjectMarkerHandled=true;
      post("WaypointClicked", { projectId, revision, waypointId: id, ctrlKey:event.originalEvent?.ctrlKey===true });
      showMediaPopup(event.features[0], event.lngLat, id, "waypoint");
    }
  });
}
for (const layer of ["guide-nodes", "guide-nodes-selected", "guide-node-labels", "guide-node-media-badges","guide-display","guide-thumbnails"]) {
  map.on("click", layer, event => {
  if(offlineSelection.active)return;
    if (routePlanning || photoViewerMarkerId || event.originalEvent?.favoriteHit || event.originalEvent?.localTrackMarkerHit) return;
    if (addMarkerKind) return;
    if (performance.now() - dragEndedAt < 180) return;
    const id = event.features?.[0]?.properties?.guideNodeId;
    if (id) {
      if(event.originalEvent?.hgProjectMarkerHandled)return;
      if(event.originalEvent)event.originalEvent.hgProjectMarkerHandled=true;
      post("GuideNodeClicked", { projectId, revision, guideNodeId: id, ctrlKey:event.originalEvent?.ctrlKey===true });
      showMediaPopup(event.features[0], event.lngLat, id, "guide");
    }
  });
}
let hoverPopup = null, hoverTimer = 0, hoverFrame = 0;
function keepPopup() {
  clearTimeout(hoverTimer);
  hoverTimer = 0;
}
function leaveMarker() {
  cancelAnimationFrame(hoverFrame);
  if (!hoverPopup || hoverTimer) return;
  hoverTimer = setTimeout(() => {
    hoverTimer = 0;
    if (!hoverPopup?.element.matches(":hover")) hoverPopup?.popup.remove();
  }, 280);
}
function trackPopup(popup, key) {
  keepPopup();
  const element = popup.getElement();
  hoverPopup = {popup, key, element};
  element.addEventListener("pointerenter", keepPopup);
  element.addEventListener("pointerleave", leaveMarker);
  popup.on("close", () => {
    if (hoverPopup?.popup === popup) { keepPopup(); hoverPopup = null; }
  });
}
const hoverLayers = [...localTrackMarkerLayers, "waypoints", "waypoints-selected", "waypoint-labels",
  "waypoint-media-badges", "waypoint-display", "waypoint-thumbnails", "guide-nodes", "guide-nodes-selected",
  "guide-node-labels", "guide-node-media-badges", "guide-display", "guide-thumbnails"];
map.on("mousemove", event => {
  cancelAnimationFrame(hoverFrame);
  if (event.originalEvent?.buttons || photoViewerMarkerId || routePlanning || draggingMarker ||
      trackEdit || offlineSelection.active || addMarkerKind || themeEditorActive || map.isMoving()) return leaveMarker();
  hoverFrame = requestAnimationFrame(() => {
    if (hoverPopup?.element.matches(":hover")) return;
    const layers = hoverLayers.filter(layer => map.getLayer(layer));
    if (!layers.length) return leaveMarker();
    const hits = map.queryRenderedFeatures(event.point, {layers});
    const local = hits.find(f => localTrackMarkerLayers.includes(f.layer.id));
    const feature = local || hits[0];
    const props = feature?.properties;
    const id = props?.waypointId || props?.guideNodeId;
    if (!id) return leaveMarker();
    const kind = local ? "local" : props.guideNodeId ? "guide" : "waypoint";
    keepPopup();
    if (hoverPopup?.key === kind + ":" + id) return;
    if (local) showLocalMarkerPopup(local, feature.geometry.coordinates);
    else showMediaPopup(feature, feature.geometry.coordinates, id, kind);
  });
});
map.getContainer().addEventListener("pointerleave", leaveMarker);
map.on("movestart", leaveMarker);
for (const layer of ["guide-segments", "guide-segments-selected"]) {
  map.on("click", layer, event => {
  if(offlineSelection.active)return;
    if (routePlanning || trackEdit || event.originalEvent?.favoriteHit || event.originalEvent?.localTrackMarkerHit || event.originalEvent?.__hgTrackHit || event.originalEvent?.hgProjectMarkerHandled) return;
    const id = event.features?.[0]?.properties?.guideSegmentId;
    if (id) post("GuideSegmentClicked", { projectId, revision, guideSegmentId: id });
  });
}

const themeStyleErrors = [];
map.on("error", event => {
  if((event.sourceId||event.error?.sourceId||"").startsWith("wx-"))return;
  if((event.sourceId||event.error?.sourceId)==="terrain-dem-source")return;
  if ((event.sourceId || event.error?.sourceId) === worldOverviewSource ||
      String(event.error?.url || "").startsWith("https://tiles.openfreemap.org/planet")) {
    console.warn("全球国家概览暂时不可用", event.error);
    return;
  }
  const message = event?.error?.message || "地图渲染发生未知错误";
  if (message.includes("-xml-") && themeStyleErrors.length < 30 && !themeStyleErrors.includes(message))
    themeStyleErrors.push(message);
  if(event.sourceId==="osm-road-source"||event.error?.sourceId==="osm-road-source"||String(event.error?.url||"").includes("hikingguide-roads.local")){
    if(Number(event.error?.status)===410||/\b410\b/.test(message))return;
    if(Date.now()-(tileErrorTimes.get("osm-roads")||0)>10000){tileErrorTimes.set("osm-roads",Date.now());post("TileError",{projectId,revision,message:"OSM路网生成失败，请检查BRouter路由数据完整性、版本及缓存目录。可放大地图后重试；原始路由数据未改变。"});}return;
  }
  const terrain = String(event.sourceId || event?.error?.sourceId || "").startsWith("dem-") || String(event?.error?.url || "").includes("hikingguide-terrain.local");
  if (terrain) {
    if (Number(event?.error?.status) === 410 || /\b410\b/.test(message)) return;
    if (Date.now() - (tileErrorTimes.get("terrain") || 0) < 10000) return;
    tileErrorTimes.set("terrain", Date.now());
    post("TileError", {projectId, revision, message:"DEM等高线或阴影生成失败，请检查DEM挂载、单位、文件完整性或缓存目录；原轨迹数据未改变。"});
    return;
  }
  const tileLike = /tile|source|http|network/i.test(message);
  const slot = rasterSlots.find(s => s.source === event.sourceId || s.source === event?.error?.sourceId);
  const key = slot?.slot || "unknown";
  if (tileLike || slot) {
    if (Date.now() - (tileErrorTimes.get(key) || 0) < 10000) return;
    tileErrorTimes.set(key, Date.now());
    const label = slot?.label || "地图图源";
    post("TileError", { projectId, revision, message: `${label}“${slot?.value?.name || "未知图源"}”部分瓦片加载失败，请检查网络或图源设置。` });
  } else post("MapError", { projectId, revision, message: "地图渲染错误，详细敏感信息已省略。" });
});

function accepts(command) {
  if (["Initialize","ClearProject","SetMapSource","SetMapLayerStack","BeginOfflineRegion","CancelOfflineRegion","ClearOfflineRegion","SetOfflineTerrain","SetOsmRoads","SetTerrainState","SetTerrainCamera","TerrainHealthResult","PauseTerrain","ClearGpuContours","SetMarkerDisplay","SetTrackDisplay","ThemeEditorMode","ThemeEditorPreview","ThemeEditorPatch"].includes(command.type)) return true;
  return command.projectId === projectId && Number(command.revision || 0) >= revision;
}

function setGeoJson(sourceId, geoJson, command, appendTracks = false) {
  if (!accepts(command)) return;
  const started = performance.now();
  if(sourceId === "tracks") { trackScene ??= new TrackScene(map); if(trackDisplay)trackScene.setDisplayStyles(trackDisplay.styles); trackScene.set(geoJson || emptyCollection, appendTracks); }
  else if(sourceId==="waypoints"||sourceId==="guideNodes"){markerDisplay??=new MarkerDisplay(map,f=>{const p=f.properties;post("MediaThumbnailRequested",{projectId,revision,...(p.guideNodeId?{guideNodeId:p.guideNodeId}:{waypointId:p.waypointId})});});markerDisplay.set(sourceId,geoJson||emptyCollection);}
  else map.getSource(sourceId)?.setData(geoJson || emptyCollection);
  if (sourceId === "tracks") lastTracks = { ...geoJson, features: trackScene.features };
  if (sourceId === "waypoints") lastWaypoints = geoJson || emptyCollection;
  if (sourceId === "guideNodes") lastGuideNodes = geoJson || emptyCollection;
  if (sourceId === "guideSegments") lastGuideSegments = geoJson || emptyCollection;
  map.once("idle", () => post("RenderMetrics", {
    projectId, revision,
    message: sourceId,
    durationMs: performance.now() - started
  }));
}

window.hikingGuideMarkerDisplayTest={
  viewer: () => {
    const center = map.getCenter();
    const canvas = map.getCanvas();
    return { id: photoViewerMarkerId, center, zoom: map.getZoom(),
      hasPopup: !!activeMediaPopup || !!localTrackPreviewPopup,
      highlighted: map.queryRenderedFeatures([canvas.clientWidth / 2, canvas.clientHeight / 2],
        {layers:["photo-viewer-marker"]}).length > 0 };
  },
 inspect:()=>({mode:markerDisplay?.mode,images:markerDisplay?.images.size,error:markerDisplay?.lastError||lastScriptError.message,urls:markerDisplay?.urls.size,pending:markerDisplay?.pending.size,features:map.getStyle().sources.waypoints?.data?.features,renderedText:map.queryRenderedFeatures({layers:['waypoint-display','guide-display'].filter(id=>map.getLayer(id))}).length,renderedThumbnails:map.queryRenderedFeatures({layers:['waypoint-thumbnails','guide-thumbnails'].filter(id=>map.getLayer(id))}).length}),
 popup:id=>{const f=(lastWaypoints.features||[]).find(f=>f.properties.waypointId===id);if(f)showMediaPopup(f,f.geometry.coordinates,id,'waypoint');},
 closePopup:()=>activeMediaPopup?.popup.remove(),
 mode:v=>markerDisplay?.setMode(v)
};
window.hikingGuideTrackSceneTest={
  camera:(zoom,bearing=0,pitch=0,center=null)=>map.jumpTo({zoom,bearing,pitch,...(center?{center}:{})}),
  inspect:()=>({zoom:map.getZoom(),center:map.getCenter(),pitch:map.getPitch(),terrain:!!map.getTerrain(),
    totalChunks:trackScene?.features.length||0,visibleChunks:map.getStyle().sources.tracks?.data?.features?.length||0,
    vertices:(trackScene?.features||[]).reduce((n,f)=>n+f.geometry.coordinates.reduce((a,s)=>a+s.length,0),0),
    sources:["tracks-active","guide-segments","guide-segments-selected","split-sections-selected","track-direction-arrows"].map(id=>map.getLayer(id)?.source),
    arrowLayout:trackScene?.arrowMetrics,arrowType:map.getLayer("track-direction-arrows")?.type,arrowImage:trackArrowImages.every(id=>map.hasImage(id)),arrowPattern:map.getLayoutProperty("track-direction-arrows","icon-image"),arrowTones:[...new Set((trackScene?.features||[]).map(f=>f.properties.arrowTone))],tolerance:map.getStyle().sources.tracks?.tolerance,
    loaded:map.isStyleLoaded()})
};

function setMapSource(payload) {
  setMapLayerStack({ settingsRevision: mapSettingsRevision + 1, base: { ...payload, sourceId: payload.id, templates: payload.tiles, visible: true }, overlay1: null, overlay2: null });
}

const rasterSlots = [
  { slot: "base", label: "底图", source: "raster-base-source", layer: "raster-base-layer" },
  { slot: "overlay1", label: "叠加层1", source: "raster-overlay-1-source", layer: "raster-overlay-1-layer" },
  { slot: "overlay2", label: "叠加层2", source: "raster-overlay-2-source", layer: "raster-overlay-2-layer" }
];
let themeEditorActive = false, themeEditorSequence = -1;
let themeEditorSlot = "base";
let themeSelectionTimer = 0;
const themeSelectionSource = "theme-editor-selection";
function showThemeSelection(feature) {
  if (!map.getSource(themeSelectionSource)) {
    if (!feature) return;
    map.addSource(themeSelectionSource,{type:"geojson",data:emptyCollection});
    for (const [suffix,type,paint] of [
      ["area","fill",{"fill-color":"#ff58ad","fill-opacity":.24}],
      ["line","line",{"line-color":"#ec218b","line-width":3.5}],
      ["point","circle",{"circle-color":"#e1248d","circle-radius":6,"circle-stroke-color":"#fff","circle-stroke-width":2}]
    ]) map.addLayer({id:themeSelectionSource+"-"+suffix,source:themeSelectionSource,type,paint,
      filter:["==",["geometry-type"],{fill:"Polygon",line:"LineString",circle:"Point"}[type]]},"tracks-normal");
  }
  map.getSource(themeSelectionSource).setData(feature
    ? {type:"Feature",geometry:feature.geometry,properties:{}} : emptyCollection);
  clearTimeout(themeSelectionTimer);
  if (feature) themeSelectionTimer = setTimeout(() => showThemeSelection(null), 450);
}
function selectThemeFeature(point,preferredLayer,requireName = false) {
  const picked = map.queryRenderedFeatures([[point.x-4,point.y-4],[point.x+4,point.y+4]])
    .find(feature=>(feature.source?.startsWith("mounted-") || feature.source?.startsWith("geodesk-") && (feature.properties?.osm_id || feature.properties?.map_feature_id)) &&
      (!themeEditorActive || feature.source === "geodesk-" + themeEditorSlot || feature.source?.startsWith("mounted-"+themeEditorSlot+"-")) &&
      (!preferredLayer || feature.sourceLayer===preferredLayer) &&
      (!requireName || feature.properties.name || feature.properties["name:zh"]) &&
      !feature.layer.id.endsWith("-style-probe"));
  showThemeSelection(picked);
  if (!picked) {post("ThemeEditorFeature",{found:false});return false;}
  const slot = rasterSlots.find(item=>"geodesk-"+item.slot===picked.source || item.mounted?.some(state=>state.id===picked.source));
  const mounted = slot?.mounted?.find(state=>state.id===picked.source);
  const theme = mounted ? mounted.adaptation : slot?.value?.theme;
  const zoom = map.getZoom();
  const renderedLayers = new Set((mounted?.vectorLayers ?? slot?.vectorLayers ?? []).map(layer=>layer.id));
  const layers = (theme?.layers || []).filter(layer=>layer.sourceLayer===picked.sourceLayer &&
    layer.minZoom<=zoom && layer.maxZoom>zoom && renderedLayers.has(picked.source+"-xml-"+layer.id) &&
    themeFilterMatches(layer.filter,picked.properties,picked.geometry.type)===true)
    .map(layer=>({id:layer.id.replace(/-mounted-\d+$/,""),ruleId:layer.ruleId,type:layer.type,phase:layer.phase,order:layer.order}));
  post("ThemeEditorFeature",{found:true,slot:slot?.slot,sourceLayer:mounted?.member.schema?.[picked.sourceLayer]??picked.sourceLayer,
    geometry:picked.geometry.type,zoom,
    osmId:picked.properties.osm_id || picked.properties.map_feature_id || (mounted ? "本地 MVT 地物" : null),properties:picked.properties,layers});
  return true;
}
function finishThemeEditor() {
  themeEditorActive=false;
  themeEditorSequence=-1;
  showThemeSelection(null);
  for(const slot of rasterSlots) {
    if(slot.editorBase){
      configureGeoDeskSlot(map,slot,slot.editorBase);
      slot.value=slot.editorBase;
      slot.editorBase=null;
    }
    for(const state of slot.mounted??[])if(state.previewTheme!==undefined){
      state.previewTheme=undefined;
      applyMountedVector(map,state);
    }
  }
  ensureRasterLayerOrder();
  releaseThemeImages(map,[...rasterSlots,...rasterSlots.flatMap(slot=>slot.mounted??[])]);
}
function applyThemeEditorPreview(payload) {
  if(!themeEditorActive || !Number.isSafeInteger(payload.sequence) || payload.sequence<=themeEditorSequence) return;
  const slot=rasterSlots.find(item=>item.slot===payload.slot);
  if(!slot) return;
  themeEditorSlot=slot.slot;
  themeEditorSequence=payload.sequence;
  showThemeSelection(null);
  for(const previous of rasterSlots) if(previous!==slot && previous.editorBase) {
    configureGeoDeskSlot(map,previous,previous.editorBase);
    previous.value=previous.editorBase;
    previous.editorBase=null;
  }
  if(!slot.value?.vector) {
    for(const state of slot.mounted??[])if(state.member.isVector){
      state.previewTheme=payload.theme??undefined;
      applyMountedVector(map,state,state.previewTheme);
    }
    ensureRasterLayerOrder();
    releaseThemeImages(map,[...rasterSlots,...rasterSlots.flatMap(slot=>slot.mounted??[])]);
    return;
  }
  slot.editorBase ??= slot.value;
  const value=payload.theme ? {...slot.editorBase,theme:payload.theme} : slot.editorBase;
  configureGeoDeskSlot(map,slot,value);
  slot.value=value;
  ensureRasterLayerOrder();
  releaseThemeImages(map,rasterSlots);
}
let mapSettingsRevision = -1;
let rasterAttribution = null;
let combinedAttribution = [];
const tileErrorTimes = new Map();
let themeRefresh;
let allThemeSourcesDirty = false;
let dirtyThemeSources = new Set();
let themeOrderMilliseconds = 0;
function refreshVisibleThemes(allSources, sources) {
  let changed = false;
  for (const slot of rasterSlots) {
    for(const state of slot.mounted??[])if(state.member.isVector&&state.visible&&(allSources||sources.has(state.id))){
      changed=applyMountedVector(map,state,state.previewTheme)||changed;
    }
    const value = slot.value;
    const source = "geodesk-"+slot.slot;
    if (!value?.vector || !value.theme || !value.visible || (!allSources&&!sources.has(source))) continue;
    changed = addThemeLayers(map,slot,source,value.theme,value) || changed;
  }
  if (changed) {
    ensureRasterLayerOrder();
    releaseThemeImages(map,[...rasterSlots,...rasterSlots.flatMap(slot=>slot.mounted??[])]);
  }
}
function scheduleThemeRefresh(source) {
  if (source) dirtyThemeSources.add(source);
  else allThemeSourcesDirty = true;
  // Batch tile notifications while moving. Flush at the normal delay on moveend.
  if (themeRefresh !== undefined) {
    if (source || map.isMoving()) return;
    clearTimeout(themeRefresh);
  }
  themeRefresh = setTimeout(()=>{
    themeRefresh = undefined;
    const allSources = allThemeSourcesDirty;
    const sources = dirtyThemeSources;
    allThemeSourcesDirty = false;
    dirtyThemeSources = new Set();
    refreshVisibleThemes(allSources, sources);
  },map.isMoving() ? 160 : 35);
}
map.on("moveend",()=>scheduleThemeRefresh());
map.on("sourcedata",event=>{
  if ((event.sourceId?.startsWith("geodesk-")||event.sourceId?.startsWith("mounted-")) && (event.coord || event.sourceDataType === "content"))
    scheduleThemeRefresh(event.sourceId);
});
function ensureRasterLayerOrder() {
  const started = performance.now();
  const order = map.getLayersOrder();
  const business = order.find(id => !worldFallbackLayers.includes(id) && !id.startsWith("osm-road-") && !id.startsWith("dem-") && !id.startsWith("geodesk-") && !id.startsWith("mounted-") &&
    !["background","raster","custom"].includes(map.getLayer(id)?.type));
  const wanted = worldFallbackLayers.filter(id => map.getLayer(id));
  const mixedSlots = new Set(rasterSlots.filter(slot => slot.mounted?.some(member => member.online)));
  for (const slot of rasterSlots) {
    if (map.getLayer(slot.layer)) wanted.push(slot.layer);
    for (const layer of slot.vectorLayers || []) if (layer.phase === "area") wanted.push(layer.id);
    for (const layer of mountedLayers(slot, mixedSlots.has(slot)))
      if (mixedSlots.has(slot) || layer.phase === "area") wanted.push(layer.id);
  }
  for (const id of ["dem-hillshade", "dem-contours-low", "dem-contours-high", "dem-gpu-contours", "dem-contour-labels"])
    if (map.getLayer(id)) wanted.push(id);
  for (const slot of rasterSlots) if (!mixedSlots.has(slot))
    for (const layer of mountedLayers(slot)) if (layer.phase === "rasterAbove") wanted.push(layer.id);
  for (const phase of ["detail", "route", "label"])
    for (const slot of rasterSlots)
      for (const layer of [...slot.vectorLayers ?? [], ...(mixedSlots.has(slot) ? [] : mountedLayers(slot))])
        if (layer.phase === phase) wanted.push(layer.id);
  const requested = new Set(wanted);
  const boundary = business ? order.indexOf(business) : order.length;
  const present = order.slice(0,boundary).filter(id=>requested.has(id));
  if (present.length !== wanted.length || present.some((id,i)=>id!==wanted[i]))
    for (const id of wanted) map.moveLayer(id,business);
  for (const id of ["guide-segments", "guide-segments-selected"]) if (map.getLayer(id) && map.getLayer("waypoints")) map.moveLayer(id, "waypoints");
  osmRoads.reorder();
  trackDisplay?.reorder();
  if (map.getLayer("elevation-hover")) map.moveLayer("elevation-hover");
  themeOrderMilliseconds += performance.now() - started;
}
let terrainSignature = "";
let lastTerrainViewport = 0;
let offlinePointer = null;
let lastOfflineFocus = 0;
let offlineFocusTimer;
function postOfflineFocus() {
  clearTimeout(offlineFocusTimer);
  offlineFocusTimer = undefined;
  lastOfflineFocus = performance.now();
  const bounds = map.getCanvas().getBoundingClientRect();
  const x = offlinePointer?.x - bounds.left;
  const y = offlinePointer?.y - bounds.top;
  const point = x >= 0 && y >= 0 && x < bounds.width && y < bounds.height
    ? map.unproject([x,y]) : map.getCenter();
  post("OfflineTileFocus",{longitude:point.lng,latitude:point.lat});
}
function queueOfflineFocus() {
  const delay = 40 - (performance.now() - lastOfflineFocus);
  if (delay <= 0) postOfflineFocus();
  else offlineFocusTimer ??= setTimeout(postOfflineFocus,delay);
}
map.getCanvasContainer().addEventListener("pointermove",event=>{
  if (event.pointerType === "touch") return;
  offlinePointer = {x:event.clientX,y:event.clientY};
  queueOfflineFocus();
});
map.getCanvasContainer().addEventListener("pointerleave",()=>{
  offlinePointer = null;
  postOfflineFocus();
});
window.addEventListener("blur",()=>{
  offlinePointer = null;
  postOfflineFocus();
});
map.on("load",postOfflineFocus);
map.on("move",queueOfflineFocus);
map.on("moveend",postOfflineFocus);
function postTerrainViewport() {
  const b=map.getBounds();
  post("TerrainViewport",{west:b.getWest(),south:b.getSouth(),east:b.getEast(),north:b.getNorth()});
}
map.on("move",()=>{if(performance.now()-lastTerrainViewport>120){lastTerrainViewport=performance.now();postTerrainViewport();}});
function setOfflineTerrain(value) {
  requestedOfflineTerrain=value;
  // 初次启用或切换山体时不启动派生请求；山体完成后由优先级回调恢复用户原设置。
  if(terrain3D.state.enabled&&!terrain3D.effective)value={...value,contours:false,hillshade:false};
  if(value.contours&&value.surface?.surfaceUrlTemplate&&(!gpuContourProbe||!map.getLayer('dem-gpu-contours'))){
    try{gpuContourProbe=new GpuContourLayer(map,e=>post('MapError',{message:'GPU等高线：'+e}));map.addLayer(gpuContourProbe,'tracks-normal');}
    catch(error){if(map.getLayer('dem-gpu-contours'))map.removeLayer('dem-gpu-contours');post('MapError',{message:'当前图形环境无法启用GPU动态等高线：'+error.message});gpuContourProbe=null;}
  }
  gpuContourProbe?.configure(value);
  postTerrainViewport();
  const signature = JSON.stringify(value);
  if (signature === terrainSignature && map.getSource("dem-hillshade")) return;
  terrainSignature = signature;
  const before = map.getStyle().layers.find(l => l.type !== "background" && l.type !== "raster")?.id;
  const definitions = [
    { id: "dem-hillshade", kind: "hillshade", visible: value.hillshade, min: 11, max: value.hillshadeMaxZoom ?? 16, opacity: value.opacity ?? .3 }
  ];
  for (const d of definitions) {
    const signature=d.kind==="hillshade"?(value.hillshadeSignature||value.signature):value.signature;
    const template=`https://hikingguide-terrain.local/${signature}/${d.kind}/{z}/{x}/{y}.png`;
    if(map.getSource(d.id)?.tiles?.[0]!==template){if(map.getLayer(d.id))map.removeLayer(d.id);if(map.getSource(d.id))map.removeSource(d.id);}
    if(!value.signature)continue;
    if(!map.getSource(d.id)&&d.visible){
      map.addSource(d.id,{type:"raster",tiles:[template],tileSize:256,minzoom:d.min,maxzoom:d.max});
      map.addLayer({id:d.id,type:"raster",source:d.id,minzoom:d.min,...(d.end?{maxzoom:d.end}:{}),paint:{"raster-opacity":d.opacity,"raster-fade-duration":0,"raster-resampling":"linear"}},before);
    }
    if(map.getLayer(d.id)){map.setLayoutProperty(d.id,"visibility",d.visible?"visible":"none");map.setPaintProperty(d.id,"raster-opacity",d.opacity);}
  }
  ensureRasterLayerOrder();
}
map.on('style.load',()=>{if(requestedOfflineTerrain)setOfflineTerrain(requestedOfflineTerrain);});
let continuitySources=null;
window.hikingGuideLayerContinuityTest={
  remember:()=>{continuitySources=new Map(map.getStyle().layers.filter(l=>l.id.startsWith("raster-")||l.id.startsWith("dem-")||l.id.startsWith("osm-road-")).filter(l=>l.source).map(l=>[l.source,map.getSource(l.source)]));},
  inspect:()=>({moving:map.isMoving()||!!terrainNavigation.gesture?.active,zoom:map.getZoom(),terrain:!!map.getTerrain(),effective:terrain3D.effective,
    sameSources:!continuitySources||[...continuitySources].every(([id,source])=>map.getSource(id)===source),
    layers:[...map.getStyle().layers.filter(l=>l.id.startsWith("raster-overlay-")||l.id.startsWith("dem-")||l.id.startsWith("osm-road-")).map(l=>({id:l.id,visible:l.layout?.visibility!=="none"})),...(gpuContourProbe?[{id:'dem-gpu-contours',visible:gpuContourProbe.active()}]:[])],roads:osmRoads.inspect().features})
};
window.hikingGuideTerrainTest = {
  camera: (zoom=15) => map.jumpTo({center:[113.32,24.42],zoom,bearing:0,pitch:0}),
  inspect: () => ({ signature: terrainSignature, zoom:map.getZoom(), hillshadeMaxZoom:map.getSource("dem-hillshade")?.maxzoom,
    gpu:gpuContourProbe?.inspect(),labelOpacity:map.getLayer("dem-contour-labels")?map.getPaintProperty("dem-contour-labels","icon-opacity"):null,
    layers:[map.getLayer('dem-hillshade')?{id:'dem-hillshade',visible:map.getLayoutProperty('dem-hillshade','visibility')!=='none',opacity:map.getPaintProperty('dem-hillshade','raster-opacity'),loaded:map.isSourceLoaded('dem-hillshade')}:null,
      gpuContourProbe?{id:'dem-gpu-contours',visible:gpuContourProbe.active(),loaded:gpuContourProbe.tiles.size>0&&gpuContourProbe.pending.size===0}:null] })
};
function setMapLayerStack(payload) {
  const incoming = Number(payload.settingsRevision);
  if (!Number.isFinite(incoming) || incoming < mapSettingsRevision) return;
  mapSettingsRevision = incoming;
  terrain3D.setOfflineBase(!!(payload.base?.offlineBase && payload.base.visible));
  configureWorldFallback(map, payload.base);
  if (startupMapLoad.waiting) {
    const base = payload.base;
    startupMapLoad.start(!!base?.sourceId && base.visible && base.opacity > 0 && !!base.templates?.length);
    if (startupMapLoad.waiting) startupMapLoad.run("overlays", () => setMapLayerStack(payload));
  }
  for (const slot of rasterSlots) {
    if (slot.slot !== "base" && startupMapLoad.waiting) continue;
    const requested = payload[slot.slot];
    let value = requested;
    if (slot.editorBase) {
      if (requested?.vector && requested.vector===slot.editorBase.vector) {
        slot.editorBase=requested;
        value={...requested,theme:slot.value?.theme};
      } else slot.editorBase=null;
    }
    configureGeoDeskSlot(map, slot, value);
    configureMountedSlot(map,slot,value);
    const signature = value?.sourceId ? JSON.stringify([value.sourceId, value.templates, value.tileSize, value.minZoom, value.maxZoom]) : null;
    if (signature !== slot.signature || (signature && !map.getSource(slot.source))) {
      if (map.getLayer(slot.layer)) map.removeLayer(slot.layer);
      if (map.getSource(slot.source)) map.removeSource(slot.source);
      if (signature && value.templates?.length) {
        map.addSource(slot.source, { type: "raster", tiles: value.templates, tileSize: value.tileSize === 512 ? 512 : 256, minzoom: value.minZoom ?? 0, maxzoom: value.maxZoom ?? 19 });
        map.addLayer({ id: slot.layer, type: "raster", source: slot.source, layout: { visibility: "none" }, paint: { "raster-opacity": value.opacity } });
      }
      slot.signature = signature;
    }
    slot.value = value;
    if (map.getLayer(slot.layer)) {
      map.setPaintProperty(slot.layer, "raster-opacity", value.opacity);
      map.setLayoutProperty(slot.layer, "visibility", value.visible ? "visible" : "none");
    }
  }
  ensureRasterLayerOrder();
  releaseThemeImages(map,[...rasterSlots,...rasterSlots.flatMap(slot=>slot.mounted??[])]);
  const seen = new Set();
  combinedAttribution = rasterSlots.filter(s => s.value?.sourceId && s.value.visible).map(s => (s.value.attribution || "").trim()).filter(a => a && !seen.has(a) && seen.add(a));
  if (payload.base?.offlineBase && payload.base.visible) combinedAttribution.push(worldFallbackAttribution);
  if (rasterAttribution) map.removeControl(rasterAttribution);
  const escape = text => text.replace(/&/g, "&amp;").replace(/</g, "&lt;").replace(/>/g, "&gt;").replace(/"/g, "&quot;");
  rasterAttribution = new maplibregl.AttributionControl({ customAttribution: combinedAttribution.map(escape).concat(['<a href="https://mapterhorn.com/attribution/">DEM · Mapterhorn</a> · <a href="https://github.com/tilezen/joerd/blob/master/docs/attribution.md">AWS Terrain Tiles / Mapzen</a>']), compact: true });
  map.addControl(rasterAttribution);
}
window.hikingGuideGeoDeskTest = {
  camera: (center, zoom, pitch = 0, bearing = 0) => map.jumpTo({center,zoom,pitch,bearing}),
  inspect: () => {
    const layers = rasterSlots.flatMap(slot => (slot.vectorLayers || []).map(l => l.id))
      .filter(id => map.getLayer(id)?.type !== "background");
    const features = layers.length ? map.queryRenderedFeatures({layers}) : [];
    const counts = Object.fromEntries(layers.map(id=>[id,0]));
    for (const feature of features) counts[feature.layer.id]++;
    return {
      rendered: features.length,
      counts,
      sources: Object.fromEntries(rasterSlots.map(s=>[s.slot,map.getSource("geodesk-"+s.slot)?.type || null])),
      examples: features.slice(0,8).map(f=>f.properties.osm_id),
      order: map.style.getLayersOrder(),
      terrain: !!map.getTerrain(),
      themes: rasterSlots.map(s=>({revision:s.vectorTheme,layerCount:s.vectorLayers?.length ?? 0})),
      themeImages: themeImageMetrics(),
      renderReady: map.loaded()
    };
  },
  click: () => {
    const ids = rasterSlots.flatMap(s => (s.vectorLayers || []).filter(l=>l.phase!=="area").map(l=>l.id));
    if (!ids.length) return null;
    for (let y=20;y<map.getCanvas().clientHeight;y+=14)
      for (let x=20;x<map.getCanvas().clientWidth;x+=14) {
        const point={x,y};
        if (!map.queryRenderedFeatures([x,y],{layers:ids}).some(feature=>feature.properties?.osm_id)) continue;
        const before=map.getContainer().querySelectorAll(".maplibregl-popup").length;
        map.fire("click",{point,lngLat:map.unproject(point),originalEvent:new MouseEvent("click")});
        return {hit:true,popupOpened:map.getContainer().querySelectorAll(".maplibregl-popup").length>before};
      }
    return null;
  }
};
window.hikingGuideMountedTest = {
  areas: () => {
    const fillLayers = map.getStyle().layers.filter(layer=>layer.type==="fill" &&
      (layer.source?.startsWith("mounted-base-") || layer.source==="geodesk-base"));
    const counts = {};
    for (const feature of fillLayers.length ? map.queryRenderedFeatures({layers:fillLayers.map(layer=>layer.id)}) : []) {
      const name = feature.sourceLayer;
      counts[name] = (counts[name]??0)+1;
    }
    return {counts, ground:map.getPaintProperty("background","background-color"),
      sky:map.getStyle().sky?.["horizon-color"], pitch:map.getPitch(), terrain:!!map.getTerrain(), moving:map.isMoving()};
  },
  rememberSources: () => { window.hikingGuideMountedTest.savedSources = new Map(
    rasterSlots.flatMap(slot=>(slot.mounted??[]).map(member=>[member.id,map.getSource(member.id)]))); },
  sourcesUnchanged: () => [...(window.hikingGuideMountedTest.savedSources??[])].every(([id,source])=>map.getSource(id)===source),
  inspect: () => ({
    layers:rasterSlots.flatMap(slot=>mountedLayers(slot)).map(l=>({id:l.id,phase:l.phase,type:map.getLayer(l.id)?.type})),
    rendered:map.queryRenderedFeatures().filter(f=>f.source?.startsWith("mounted-")).length,
    sources:rasterSlots.flatMap(slot=>(slot.mounted??[]).map(state=>({id:state.id,type:map.getSource(state.id)?.type,opacity:state.opacity,
      loaded:map.isSourceLoaded(state.id),readyTiles:map.style.tileManagers[state.id]?._inViewTiles.getAllTiles().filter(t=>t.state==="loaded").length??0}))),
    order:map.getLayersOrder(),terrain:!!map.getTerrain(),
    baseRasterReady:map.style.tileManagers["raster-base-source"]?._inViewTiles.getAllTiles().filter(t=>t.state==="loaded").length??0
  }),
  pixelResult: null,
  pixels: async (slot,z,x,y) => {
    window.hikingGuideMountedTest.pixelResult=null;
    try {
      const layer=rasterSlots.find(s=>s.slot===slot)?.mounted?.find(s=>!s.member.isVector);
      if(!layer)throw new Error("no raster");
      const uri=layer.member.url.replace("{z}",z).replace("{x}",x).replace("{y}",y);
      const response=await fetch(uri);
      if(!response.ok)throw new Error("HTTP "+response.status);
      const bitmap=await createImageBitmap(await response.blob());
      const canvas=document.createElement("canvas");
      canvas.width=bitmap.width;canvas.height=bitmap.height;
      const ctx=canvas.getContext("2d",{willReadFrequently:true});
      ctx.drawImage(bitmap,0,0);
      const original=ctx.getImageData(0,0,canvas.width,canvas.height).data;
      ctx.fillStyle="rgb(20,80,120)";ctx.fillRect(0,0,canvas.width,canvas.height);
      ctx.globalAlpha=.5;ctx.drawImage(bitmap,0,0);
      const blend=ctx.getImageData(0,0,canvas.width,canvas.height).data;
      let transparent=0,partial=0,opaque=0,untouched=0,mismatch=0;
      for(let i=0;i<original.length;i+=4){
        const a=original[i+3];
        if(a===0){transparent++;if(blend[i]===20&&blend[i+1]===80&&blend[i+2]===120)untouched++;}
        else if(a===255)opaque++;
        else partial++;
        for(let component=0;component<3;component++){
          const expected=[20,80,120][component]+(original[i+component]-[20,80,120][component])*a/510;
          if(Math.abs(expected-blend[i+component])>4){mismatch++;break;}
        }
      }
      bitmap.close();
      window.hikingGuideMountedTest.pixelResult={transparent,partial,opaque,untouched,mismatch,
        width:canvas.width,height:canvas.height,mime:response.headers.get("Content-Type")};
    }catch(error){window.hikingGuideMountedTest.pixelResult={error:String(error)};}
  }
};
window.hikingGuideThemeTest = {
  inspect: (queryFeatures = true) => {
    const ids = rasterSlots.flatMap(s => (s.vectorLayers || []).filter(l => l.rule).map(l => l.id));
    const rendered = queryFeatures && ids.length
      ? map.queryRenderedFeatures().filter(f=>f.layer.id.includes("-xml-")) : [];
    const bySource = {};
    for (const f of rendered) bySource[f.sourceLayer] = (bySource[f.sourceLayer] || 0) + 1;
    const order = map.style.getLayersOrder();
    const gpu = order.indexOf("dem-gpu-contours");
    const ordered = gpu >= 0 && rasterSlots.flatMap(s=>s.vectorLayers || []).every(l =>
      l.phase === "area" ? order.indexOf(l.id) < gpu : order.indexOf(l.id) > gpu);
    return {drawn:rendered.length, bySource, ordered, terrain:!!map.getTerrain(), ready:map.loaded(),
      images:themeImageMetrics(), loadedImages:map.listImages().filter(id=>id.startsWith("eh-")).length,
      work:themeWorkMetrics(), orderMilliseconds:themeOrderMilliseconds,
      revisions:rasterSlots.map(s=>s.vectorTheme), layers:ids.length, errors:[...themeStyleErrors]};
  },
  sourceInstance: () => map.getSource("geodesk-base"),
  selectVisibleFeature: (preferredLayer, requireName = false) => {
    if (!themeEditorActive) return false;
    for (let y=30;y<map.getCanvas().clientHeight;y+=22)
      for (let x=30;x<map.getCanvas().clientWidth;x+=22)
        if (map.queryRenderedFeatures([x,y]).some(f=>f.source?.startsWith("geodesk-")&&f.layer.id.includes("-xml-")&&
            f.source==="geodesk-"+themeEditorSlot &&
            (!preferredLayer || f.sourceLayer===preferredLayer) &&
            (!requireName || f.properties.name || f.properties["name:zh"])))
          return selectThemeFeature({x,y},preferredLayer,requireName);
    return false;
  },
  visibleEditedStyles: () => {
    const ids = new Set(map.queryRenderedFeatures().map(f => f.layer.id));
    return rasterSlots.flatMap(slot => (slot.vectorLayers || []).filter(layer => ids.has(layer.id)).map(layer => ({
      paint: layer.spec?.paint, layout: layer.spec?.layout, type: layer.spec?.type
    })));
  },
  visibleTintedSymbols: () => {
    const tinted = new Set(rasterSlots.flatMap(slot => (slot.value?.theme?.images || [])
      .filter(image=>image.tint && map.hasImage(image.id)).map(image=>image.id)));
    return map.queryRenderedFeatures().filter(f => tinted.has(f.layer.layout?.["icon-image"])).length;
  },
  beginProfile: () => {
    const profile = window.hikingGuideThemeProfile = {results:{},longTasks:[]};
    if (globalThis.PerformanceObserver?.supportedEntryTypes?.includes("longtask")) {
      profile.observer = new PerformanceObserver(list=>{
        for (const item of list.getEntries()) profile.longTasks.push(item.duration);
        if (profile.longTasks.length > 512) profile.longTasks.splice(0,profile.longTasks.length-512);
      });
      profile.observer.observe({type:"longtask"});
    }
    return true;
  },
  edit: (type,index) => {
    const slot = rasterSlots[0], profile = window.hikingGuideThemeProfile;
    if (!profile || !slot.vectorTheme) return false;
    const visible = new Set(map.queryRenderedFeatures().map(feature=>feature.layer.id));
    const isIcon = type === "icon";
    const kind = isIcon ? "layout" : "paint";
    const property = isIcon ? "icon-image" : type === "color" ? "line-color" : "line-width";
    const layer = slot.vectorLayers.find(entry=> visible.has(entry.id) &&
      (isIcon ? typeof entry.spec?.layout[property] === "string" : entry.spec?.type === "line"));
    if (!layer) return false;
    const previous = layer.spec[kind][property];
    const replacement = isIcon ? map.listImages().find(id=>id.startsWith("eh-") && id!==previous)
      : type === "color" ? "#ab11ef" : Number(previous || 1) + 2;
    if (replacement == null || replacement===previous) return false;
    const id = layer.id.slice("geodesk-base-xml-".length);
    const revision = slot.vectorTheme;
    const source = map.getSource("geodesk-base");
    const sequence = (slot.previewSequence ?? 0)+1;
    const start = performance.now();
    const applied = updateThemePreview(map,slot,{revision,sequence,patches:[{id,kind,property,value:replacement}]});
    const obsolete = updateThemePreview(map,slot,{revision,sequence:sequence-1,patches:[{id,kind,property,value:previous}]});
    map.once("render",()=>{
      const get = kind==="paint" ? map.getPaintProperty.bind(map) : map.getLayoutProperty.bind(map);
      profile.results[index]={...applied,type,visibleMilliseconds:performance.now()-start,
        retainedSource:source===map.getSource("geodesk-base"),retainedValue:get(layer.id,property)===replacement,
        obsoleteIgnored:!obsolete.accepted};
      updateThemePreview(map,slot,{revision,sequence:sequence+1,patches:[{id,kind,property,reset:true}]});
    });
    return true;
  },
  profile: () => ({results:window.hikingGuideThemeProfile?.results || {},longTasks:window.hikingGuideThemeProfile?.longTasks || []})
};
window.hikingGuideRasterTest = {
  inspect: () => ({ revision: mapSettingsRevision, slots: rasterSlots.map(s => ({ slot: s.slot, sourceId: s.value?.sourceId || null, templates: map.getSource(s.source)?.tiles || [], loaded: map.getSource(s.source) ? map.isSourceLoaded(s.source) : false, opacity: map.getLayer(s.layer) ? map.getPaintProperty(s.layer, "raster-opacity") : null, visible: map.getLayer(s.layer) ? map.getLayoutProperty(s.layer, "visibility") : "none" })), layers: map.getStyle().layers.map(l => ({ id: l.id, type: l.type })), attribution: combinedAttribution, center: map.getCenter(), zoom: map.getZoom(), bearing: map.getBearing(), pitch: map.getPitch(), tracks: lastTracks.features.length, nodes: lastGuideNodes.features.length, waypoints: lastWaypoints.features.length, favorites: lastFavorites.features.length }),
  camera: (zoom = 12) => map.jumpTo({ center: [113.3, 23.1], zoom, bearing: 17, pitch: 20 }),
  sourceInstance: slot => map.getSource(rasterSlots.find(s => s.slot === slot).source),
  failOverlay: () => map.fire("error", {sourceId:"raster-overlay-1-source", error: new Error("simulated tile failure")})
};

function setSelection(payload) {
  selected = payload || { kind: "none", objectId: null };
  const id = selected.objectId || "__none__";
  map.setFilter("tracks-selected", ["in", ["get", "trackId"], ["literal", selectedTrackIds.length ? selectedTrackIds : selected.kind === "track" ? [id] : []]]);
  map.setFilter("waypoints-selected", ["==", ["get", "waypointId"], selected.kind === "waypoint" ? id : "__none__"]);
  map.setFilter("guide-nodes-selected", ["==", ["get", "guideNodeId"], selected.kind === "guidenode" ? id : "__none__"]);
  map.setFilter("guide-segments-selected", ["==", ["get", "guideSegmentId"], selected.kind === "guidesegment" ? id : "__none__"]);
  trackDisplay?.select({trackIds:selectedTrackIds.length?selectedTrackIds:selected.kind==="track"?[id]:[],sectionIds:selectedSplitSectionIds,guideSegmentId:selected.kind==="guidesegment"?id:null});
  trackScene?.setArrowSelection({trackIds:selectedTrackIds.length?selectedTrackIds:selected.kind==="track"?[id]:[],sectionIds:selectedSplitSectionIds,guideSegmentId:selected.kind==="guidesegment"?id:null});
}

function clearTrackEdit() {
  trackEdit = null; draggingTrackHandle = null; map.dragPan.enable();
  trackEditHandles = emptyCollection;
  trackEditRange = emptyCollection;
  map.getSource("trackEditHandles")?.setData(emptyCollection);
  map.getSource("trackEditRange")?.setData(emptyCollection);
}

listen(async command => {
  try {
    const payload = command.payload || {};
    switch (command.type) {
      case "SetFavorites": {
        const incoming = Number(command.revision || 0);
        if (incoming < favoritesRevision) break;
        favoritesRevision = incoming;
        if (!favoriteImageReady) favoriteImageReady = loadFavoriteSymbol(payload.style);
        await favoriteImageReady;
        if (incoming !== favoritesRevision) break;
        favoriteInteraction.thresholdX = payload.dragThresholdX || 4;
        favoriteInteraction.thresholdY = payload.dragThresholdY || 4;
        favoriteInteraction.applyData(payload.geoJson || emptyCollection, payload.visible, payload.style, payload.selectedFavoriteId, payload.selectionRevision);
        break;
      }
      case "SetSelectedFavorite": favoriteInteraction.select(payload.favoriteId, payload.selectionRevision); break;
      case "ShowFavoriteHover": favoriteInteraction.showHover(payload, Number(command.revision)); break;
      case "CloseFavoritePopup": favoriteInteraction.closeHover(); break;
      case "CancelFavoriteDrag": favoriteInteraction.cancelDrag(); break;
      case "EndFavoriteMove": favoriteInteraction.endMove(payload); break;
      case "FlyToFavorite":
        if (Number(command.revision || 0) === favoritesRevision) {
          suppressNextViewPersistence = true;
          map.flyTo({ center: [payload.longitude, payload.latitude], zoom: Math.max(map.getZoom(), payload.minimumZoom), duration: 400 });
        }
        break;
      case "RunFavoritesSmoke":
        await favoriteImageReady;
        post("FavoritesSmokeCompleted", { revision: favoritesRevision, message: JSON.stringify({
          layerPresent: !!map.getLayer("favorites-symbol-layer"), imagePresent: map.hasImage("favorite-purple-star"),
          visible: map.getLayoutProperty("favorites-symbol-layer", "visibility") !== "none",
          featureCount: lastFavorites.features.length,
          sourceFavoriteCount: new Set(map.querySourceFeatures("favorites").map(f => f.properties.favoriteId)).size,
          latitude: map.getCenter().lat, longitude: map.getCenter().lng, zoom: map.getZoom() }) });
        break;
      case "SetTrackDisplay":
        trackDisplay??=new TrackDisplay(map);trackDisplay.configure(payload);
        trackScene??=new TrackScene(map);trackScene.setDisplayStyles(trackDisplay.styles);setSelection(selected);break;
      case "SetTrackEndpoints": if(accepts(command)){trackDisplay??=new TrackDisplay(map);trackDisplay.setEndpoints(payload.geoJson||emptyCollection);}break;
      case "Initialize":
        trackDisplay?.setEndpoints(emptyCollection);
        if(projectId!==command.projectId)markerDisplay?.reset();else if(revision!==Number(command.revision||0))markerDisplay?.beginRevision();
        clearTrackEdit();
        projectId = command.projectId;
        revision = Number(command.revision || 0);
        break;
      case "ClearProject":
        kilometerMarks?.clear();
        routePlanning = false; setPlanningCursor();
        map.getSource("routePreviewLegs")?.setData(emptyCollection);
        setRoutePoints(null);
        clearTrackEdit();
        projectId = null; revision = 0;
        selectedTrackIds = []; selectedSplitSectionIds = [];
        setPhotoViewerMarker({});
        map.getSource("tracks")?.setData(emptyCollection);
        markerDisplay?.reset();markerHover?.remove();trackDisplay?.setEndpoints(emptyCollection);trackScene?.set(emptyCollection); lastTracks = emptyCollection; lastWaypoints = emptyCollection; lastGuideNodes = emptyCollection; lastGuideSegments = emptyCollection;
        map.getSource("splitSections")?.setData(emptyCollection);
        lastSplitSections = emptyCollection;
        map.getSource("directionArrows")?.setData(emptyCollection);
        map.getSource("waypoints")?.setData(emptyCollection);
        map.getSource("guideNodes")?.setData(emptyCollection);
        map.getSource("guideSegments")?.setData(emptyCollection);
        map.getSource("elevationHover")?.setData(emptyCollection);
        setSelection({ kind: "none", objectId: null });
        break;
      case "SetMapSource": setMapSource(payload); break;
      case "SetMarkerDisplay": markerDisplay??=new MarkerDisplay(map,f=>{const p=f.properties;post("MediaThumbnailRequested",{projectId,revision,...(p.guideNodeId?{guideNodeId:p.guideNodeId}:{waypointId:p.waypointId})});});markerDisplay.setMode(payload.mode);localTrackMarkerMode=payload.mode;localTrackMarkers?.setMode(localTrackMarkerMode);break;
      case "SetMapLayerStack": setMapLayerStack(payload);markerDisplay??=new MarkerDisplay(map,f=>{const p=f.properties;post("MediaThumbnailRequested",{projectId,revision,...(p.guideNodeId?{guideNodeId:p.guideNodeId}:{waypointId:p.waypointId})});});markerDisplay.setMode(payload.markerDisplayMode??3);localTrackMarkerMode=payload.markerDisplayMode??3;localTrackMarkers?.setMode(localTrackMarkerMode);break;
      case "ThemeEditorMode": if(payload.enabled){themeEditorActive=true;themeEditorSequence=-1;}else finishThemeEditor();break;
      case "ThemeEditorPreview": applyThemeEditorPreview(payload);break;
      case "ThemeEditorPatch": {
        const slot=rasterSlots.find(item=>item.slot===payload.slot);
        if(themeEditorActive && slot?.editorBase) updateThemePreview(map,slot,payload);
        break;
      }
      case "SetOfflineTerrain": startupMapLoad.run("derived", () => setOfflineTerrain(payload)); break;
      case "BeginOfflineRegion": offlineSelection.begin(); break;
      case "CancelOfflineRegion": offlineSelection.cancel(); break;
      case "ClearOfflineRegion": offlineSelection.clear(); break;
      case "SetOsmRoads": startupMapLoad.run("roads", () => { osmRoads.configure(payload); ensureRasterLayerOrder(); }); break;
      case "SetTerrainState":
        requestedTerrainState=payload;
        if(startupMapLoad.waiting&&payload.enabled&&payload.camera&&!offlineSelection.active){
          suppressNextViewPersistence=true;
          map.jumpTo({center:[payload.camera.longitude,payload.camera.latitude],zoom:payload.camera.zoom,bearing:payload.camera.bearing,pitch:0});
        }
        startupMapLoad.run("terrain",()=>{if(offlineSelection.active)offlineTerrainBefore=requestedTerrainState;else terrain3D.update(requestedTerrainState);});
        break;
      case "TerrainHealthResult": terrain3D.health(payload); break;
      case "SetTerrainCamera": terrain3D.resetCamera(payload.northUp,payload.pitch);break;
      case "PauseTerrain":
        requestedTerrainState={...(requestedTerrainState||terrain3D.state),enabled:false};
        startupMapLoad.run("terrain",()=>terrain3D.update(requestedTerrainState));break;
      case "ClearGpuContours":
        if(gpuContourProbe){gpuContourProbe.configure({...gpuContourProbe.config,contours:false});gpuContourProbe.releaseTiles();}break;
      case "SetKilometerMarks": kilometerMarks??=new KilometerMarks(map);kilometerMarks.set(payload.geoJson);break;
      case "SetTracks": setGeoJson("tracks", payload.geoJson, command); break;
      case "AppendTracks": setGeoJson("tracks", payload.geoJson, command, true); break;
      case "PrioritizeTrackLayer":
        trackDisplay?.prioritize(payload.layer);
        break;
      case "SetLocalTrackPreview": {
        if (payload.order < localTrackPreviewOrder) break;
        localTrackPreviewOrder = payload.order;
        localTrackPreviewPopup?.remove();
        localTrackPreviewPopup = null;
        const data = Array.isArray(payload.geoJson?.features) ? payload.geoJson : emptyCollection;
        const lines = data.features.filter(f => f.geometry.type === "LineString");
        hasLocalTracks = lines.length > 0;
        map.getSource("localTrackPreview")?.setData({ ...data, features: lines });
        localTrackMarkers ??= new MarkerDisplay(map, f => post("LocalTrackThumbnailRequested", {
          waypointId: f.properties.waypointId, requestId: localTrackPreviewOrder
        }), 10);
        localTrackMarkers.reset();
        localTrackMarkers.setMode(localTrackMarkerMode);
        localTrackMarkers.set("localTrackMarkers", { ...data, features: data.features.filter(f => f.geometry.type === "Point") });
        selectLocalTracks(payload.selected);
        const focus = new Set(payload.focus ?? []);
        const toFit = payload.fit ? data.features : data.features.filter(f => focus.has(f.properties.trackId));
        if (toFit.length) {
          const bounds = new maplibregl.LngLatBounds();
          const first = toFit[0].geometry;
          const anchor = first.type === "Point" ? first.coordinates[0] : first.coordinates[0][0];
          for (const feature of toFit) {
            const { type, coordinates } = feature.geometry;
            for (const point of type === "Point" ? [coordinates] : coordinates)
              bounds.extend([point[0] + 360 * Math.round((anchor - point[0]) / 360), point[1]]);
          }
          if (!bounds.isEmpty()) map.fitBounds(bounds, { padding: 48, maxZoom: 17, duration: 350 });
        }
        break;
      }
      case "SetLocalTrackSelection":
        if (payload.order === localTrackPreviewOrder) selectLocalTracks(payload.selected);
        break;
      case "SetLocalTrackThumbnail":
        if (payload.order === localTrackPreviewOrder) localTrackMarkers?.thumbnail(payload.id, payload.url);
        break;
      case "SetOsmHikingRoutePreview": {
        if (payload.order < osmHikingRouteOrder) break;
        osmHikingRouteOrder = payload.order;
        const data = Array.isArray(payload.geoJson?.features) ? payload.geoJson : emptyCollection;
        map.getSource("osmHikingRoutePreview")?.setData(data);
        if (payload.fit && data.features.length) {
          const bounds = new maplibregl.LngLatBounds();
          const anchor = data.features[0].geometry.coordinates[0][0][0];
          for (const feature of data.features)
            for (const line of feature.geometry.coordinates)
              for (const point of line) bounds.extend([point[0] + 360 * Math.round((anchor - point[0]) / 360), point[1]]);
          if (!bounds.isEmpty()) map.fitBounds(bounds, { padding: 48, maxZoom: 17, duration: 350 });
        }
        break;
      }
      case "SetSplitSections":
        if (accepts(command)) lastSplitSections = payload.geoJson || emptyCollection;
        setGeoJson("splitSections", payload.geoJson, command);
        break;
      case "SetTrackDirectionArrows": setGeoJson("directionArrows", payload.geoJson, command); break;
      case "SetSplitSectionSelection":
        if (accepts(command)) {
          selectedTrackIds = payload.trackIds || [];
          selectedSplitSectionIds = payload.ids || [];
          map.setFilter("split-sections-selected", ["in", ["get", "splitSectionId"], ["literal", payload.ids || []]]);
          setSelection(selected);
        }
        break;
      case "SetWaypoints": setGeoJson("waypoints", payload.geoJson, command); break;
      case "SetGuideNodes": setGeoJson("guideNodes", payload.geoJson, command); break;
      case "SetGuideSegments": setGeoJson("guideSegments", payload.geoJson, command); break;
      case "SetSelection": if (accepts(command)) setSelection(payload); break;
      case "SetElevationHover":
        if (accepts(command)) map.getSource("elevationHover")?.setData(
          Number.isFinite(payload.latitude) && Number.isFinite(payload.longitude)
            ? { type: "FeatureCollection", features: [{ type: "Feature", geometry: { type: "Point", coordinates: [payload.longitude, payload.latitude] }, properties: {} }] }
            : emptyCollection);
        break;
      case "PanMapKey": window.hikingGuidePanKey(payload.code); break;
      case "BeginRoutePlanning":
        if (accepts(command)) { routePlanning = true; setPlanningCursor(); map.getCanvas().style.cursor = "crosshair"; }
        break;
      case "EndRoutePlanning":
        if (accepts(command)) {
          routePlanning = false; setPlanningCursor(); map.getCanvas().style.cursor = "";
          map.getSource("routePreviewLegs")?.setData(emptyCollection);
          setRoutePoints(null);
        }
        break;
      case "SetRoutePreview":
        if (accepts(command)) {
          map.getSource("routePreviewLegs")?.setData(payload.legs || emptyCollection);
          setRoutePoints(payload.showVia || !payload.points ? payload.points : {
            ...payload.points, features: payload.points.features.filter(f => ["Start","End"].includes(f.properties.role))
          });
        }
        break;
      case "BeginTrackEdit":
        if (accepts(command) && Number(payload.editContextVersion ?? 0) >= trackEditContextVersion) {
          trackEditContextVersion = Number(payload.editContextVersion ?? 0);
          clearTrackEdit();
          trackEdit = { trackId: payload.trackId,
            geometryRevision: payload.geometryRevision, editSessionId: payload.editSessionId };
        }
        break;
      case "EndTrackEdit": if (accepts(command) && Number(payload.editContextVersion ?? 0) >= trackEditContextVersion) { trackEditContextVersion = Number(payload.editContextVersion ?? 0); clearTrackEdit(); } break;
      case "SetTrackEditHandles":
        if (accepts(command) && trackEdit && payload.trackId === trackEdit.trackId &&
            payload.geometryRevision === trackEdit.geometryRevision &&
            payload.editSessionId === trackEdit.editSessionId) {
          trackEditHandles = { type: "FeatureCollection", features: (payload.handles || []).map(item => ({
            type: "Feature", geometry: { type: "Point", coordinates: [item.longitude, item.latitude] },
            properties: { pointId: item.pointId, selected: item.selected === true }
          })) };
          map.getSource("trackEditHandles")?.setData(trackEditHandles);
        }
        break;
      case "PreviewTrackRange":
        if (accepts(command) && trackEdit && payload.trackId === trackEdit.trackId &&
            payload.geometryRevision === trackEdit.geometryRevision &&
            payload.editSessionId === trackEdit.editSessionId) {
          trackEditRange = payload.geoJson || emptyCollection;
          map.getSource("trackEditRange")?.setData(trackEditRange);
        }
        break;
      case "RunP6TrackEditSmoke":
        if (accepts(command) && trackEdit) {
          const context = { ...trackEdit };
          post("TrackEditLineClicked", { projectId, revision, ...context,
            latitude: payload.clickLatitude, longitude: payload.clickLongitude, zoom: map.getZoom() });
          setTimeout(() => {
            if (trackEdit?.editSessionId !== context.editSessionId) return;
            post("TrackPointDragEnded", { projectId, revision, ...context,
              trackPointId: payload.pointId, latitude: payload.newLatitude,
              longitude: payload.newLongitude });
          }, 750);
        }
        break;
      case "RunP61SplitSectionSmoke":
        if (accepts(command)) {
          const feature = lastSplitSections.features?.find(item =>
            item.properties?.splitSectionId === payload.splitSectionId);
          const point = feature?.geometry?.coordinates?.[0]?.[0];
          if (feature && point) {
            post(payload.contextMenu ? "SplitSectionContextMenuRequested" : "SplitSectionClicked",
              { projectId, revision, trackId: feature.properties.trackId,
                splitSectionId: feature.properties.splitSectionId,
                geometryRevision: feature.properties.geometryRevision,
                ctrlKey: payload.ctrlKey === true,
                latitude: point[1], longitude: point[0], screenX: 100, screenY: 100 });
          }
        }
        break;
      case "RunP62TrackClickSmoke":
        if (accepts(command) && payload.trackId)
          post("TrackClicked", { projectId, revision, trackId: payload.trackId });
        break;
      case "RunP62RightClickSmoke":
        if (accepts(command) && trackEdit?.trackId === payload.trackId)
          post("SplitSectionContextMenuRequested", { projectId, revision,
            trackId: payload.trackId, splitSectionId: payload.splitSectionId,
            geometryRevision: trackEdit.geometryRevision, editSessionId: trackEdit.editSessionId,
            latitude: payload.latitude, longitude: payload.longitude, zoom: map.getZoom(),
            screenX: 100, screenY: 100 });
        break;
      case "RunP7PlanningClickSmoke":
        if (accepts(command) && routePlanning)
          post("RoutePlanningPointPicked", { projectId, revision,
            latitude: payload.latitude, longitude: payload.longitude });
        break;
      case "SetMarkerPopupMedia":
        if (accepts(command) &&
            /^https:\/\/hikingguide-media\.local\/media\/[a-f0-9]{32}\.png$/.test(payload.thumbnailUrl || "")) {
          markerDisplay?.thumbnail(payload.markerId,payload.thumbnailUrl);
          if(activeMediaPopup?.markerId!==payload.markerId)break;
          const preview = document.createElement("img");
          preview.src = payload.thumbnailUrl;
          preview.alt = "图片缩略图";
          preview.style.cssText = "width:100%;max-width:240px;height:100%;object-fit:contain";
          preview.addEventListener("load", () => post("MediaThumbnailReady", { projectId, revision, waypointId: payload.markerId }));
          preview.addEventListener("error", () => post("MapError", { projectId, revision, message: "地图图片缩略图资源加载失败" }));
          activeMediaPopup.thumbnail.replaceChildren(preview);
        }
        break;
      case "SetMarkerPopupError":
        if(accepts(command)){
          markerDisplay?.thumbnail(payload.markerId,null);
          if(activeMediaPopup?.markerId===payload.markerId)
            activeMediaPopup.thumbnail.textContent = payload.message || "图片缩略图不可用";
        }
        break;
      case "FitBounds":
        if (accepts(command)) map.fitBounds([[payload.west, payload.south], [payload.east, payload.north]], { padding: payload.padding ?? 48, maxZoom: 18, duration: 350 });
        break;
      case "SetView":
        if (accepts(command)) {
          const terrainRequested=startupMapLoad.waiting?requestedTerrainState?.enabled:terrain3D.state.enabled;
          if(terrainRequested&&!payload.restoreTerrainCamera&&!payload.terrainUserIntent)break;
          suppressNextViewPersistence = payload.suppressPersistence === true;
          const options = { duration: 250 };
          if (Number.isFinite(payload.longitude) && Number.isFinite(payload.latitude)) options.center = [payload.longitude, payload.latitude];
          if (Number.isFinite(payload.zoom)) options.zoom = payload.zoom;
          if (Number.isFinite(payload.bearing)) options.bearing = payload.bearing;
          if (Number.isFinite(payload.pitch)) options.pitch = terrainRequested&&!payload.restoreTerrainCamera?map.getPitch():payload.pitch;
          if (options.center && typeof payload.placeName === "string" && payload.placeName) {
            placeSearchMarker?.remove();
            const pin = document.createElement("div");
            pin.className = "place-search-highlight";
            const name = document.createElement("span");
            name.textContent = payload.placeName;
            name.style.cssText = "position:absolute;bottom:12px;left:50%;transform:translateX(-50%);padding:4px 8px;border-radius:5px;background:#173958;color:white;font:bold 14px sans-serif;white-space:nowrap;box-shadow:0 1px 5px #0006";
            pin.style.cssText = "width:12px;height:12px;border:2px solid white;border-radius:50%;background:#0078d4;box-shadow:0 0 0 3px #0078d480;pointer-events:none";
            pin.append(name);
            placeSearchMarker = new maplibregl.Marker({element:pin, anchor:"center"}).setLngLat(options.center).addTo(map);
            options.padding = {top:0,right:0,bottom:0,left:0};
          }
          if(startupMapLoad.waiting)map.jumpTo(options);else map.easeTo(options);
        }
        break;
      case "ClearPlaceSearchHighlight":
        if (accepts(command)) {
          placeSearchMarker?.remove();
          placeSearchMarker = null;
        }
        break;
      case "SetPhotoViewerMarker": setPhotoViewerMarker(payload); break;
      case "FlyToWaypoint":
        if (accepts(command)) map.flyTo({ center: [payload.longitude, payload.latitude], zoom: Math.max(map.getZoom(), payload.minimumZoom ?? 16), duration: 450 });
        break;
      case "RunInteractionSmoke":
        if (accepts(command)) runInteractionSmoke();
        break;
      case "RunP5InteractionSmoke":
        if (accepts(command)) runP5InteractionSmoke();
        break;
      case "RunP51MediaSmoke":
        if (accepts(command)) {
          const feature = (lastWaypoints.features || []).find(item => Number(item.properties?.mediaInternalCount || 0) > 0);
          if (feature) showMediaPopup(feature, feature.geometry.coordinates, feature.properties.waypointId, "waypoint");
        }
        break;
      case "BeginSnapLocationPick":
        if (accepts(command)) {
          addMarkerKind = null;
          snapPickNodeId = payload.guideNodeId || null;
          map.getCanvas().style.cursor = snapPickNodeId ? "crosshair" : "";
        }
        break;
      case "BeginMarkerAdd":
        if (accepts(command)) {
          snapPickNodeId = null;
          addMarkerKind = payload.guideNode === true ? "guide" : "waypoint";
          map.getCanvas().style.cursor = "crosshair";
        }
        break;
      case "RunP5MarkerAddSmoke":
        if (accepts(command) && addMarkerKind) {
          post("MarkerAddLocationPicked", { projectId, revision, latitude: payload.latitude,
            longitude: payload.longitude, message: addMarkerKind });
          addMarkerKind = null;
          map.getCanvas().style.cursor = "";
        }
        break;
      case "RunP5WaypointEditSmoke":
        if (accepts(command)) {
          const feature = lastWaypoints.features?.[0];
          if (feature) post("WaypointDragEnded", { projectId, revision, waypointId: feature.properties.waypointId,
            latitude: feature.geometry.coordinates[1] + 0.00001, longitude: feature.geometry.coordinates[0] });
        }
        break;
      case "RunP5GuideEditSmoke":
        if (accepts(command)) {
          const feature = lastGuideNodes.features?.[0];
          if (feature) post("GuideNodeDragEnded", { projectId, revision, guideNodeId: feature.properties.guideNodeId,
            latitude: feature.geometry.coordinates[1] + 0.00001, longitude: feature.geometry.coordinates[0] });
        }
        break;
    }
  } catch (error) {
    post("MapError", { projectId, revision, message: error?.message || "执行地图命令失败" });
  }
});

function runInteractionSmoke() {
  const trackFeatures = lastTracks.features || [];
  const waypointFeatures = lastWaypoints.features || [];
  const coordinates = [];
  for (const feature of trackFeatures) for (const segment of feature.geometry?.coordinates || []) coordinates.push(...segment);
  if (coordinates.length) {
    let west = Infinity, south = Infinity, east = -Infinity, north = -Infinity;
    for (const [longitude, latitude] of coordinates) {
      west = Math.min(west, longitude); south = Math.min(south, latitude);
      east = Math.max(east, longitude); north = Math.max(north, latitude);
    }
    map.fitBounds([[west, south], [east, north]], { padding: 48, duration: 0 });
  }
  const center = map.getCenter();
  for (let index = 0; index < 20; index++) {
    map.jumpTo({ center: [center.lng + index * 0.00005, center.lat - index * 0.00003], zoom: 13 + (index % 2) });
  }
  const trackId = trackFeatures[0]?.properties?.trackId;
  for (let index = 0; index < 10 && trackId; index++) post("TrackClicked", { projectId, revision, trackId });
  for (let index = 0; index < Math.min(10, waypointFeatures.length); index++) {
    const waypointId = waypointFeatures[index]?.properties?.waypointId;
    if (waypointId) post("WaypointClicked", { projectId, revision, waypointId });
  }
  post("InteractionSmokeCompleted", {
    projectId, revision,
    message: `缩放/平移20次，轨迹选择${trackId ? 10 : 0}次，标注选择${Math.min(10, waypointFeatures.length)}次`
  });
}

function runP5InteractionSmoke() {
  const nodes = lastGuideNodes.features || [];
  const segments = lastGuideSegments.features || [];
  for (const feature of nodes) {
    const guideNodeId = feature.properties?.guideNodeId;
    if (guideNodeId) post("GuideNodeClicked", { projectId, revision, guideNodeId });
  }
  for (const feature of segments) {
    const guideSegmentId = feature.properties?.guideSegmentId;
    if (guideSegmentId) post("GuideSegmentClicked", { projectId, revision, guideSegmentId });
  }
  post("InteractionSmokeCompleted", { projectId, revision, message: `攻略节点选择${nodes.length}次，攻略分段选择${segments.length}次` });
}



 
// Weather is transient and never enters the project sources.
{
 let marker, cover, picked, badge;
 let warningTimer;
 let current=null, pending=null, serial=0, lastTile=0, throttle=0;
 const frames=new Map(), cache=new Map();
 async function tileContent(data,frame,z,x,y){
   const bitmap=await createImageBitmap(new Blob([data]));
   const canvas=document.createElement("canvas");
   canvas.width=canvas.height=64;
   const ctx=canvas.getContext("2d");
   ctx.drawImage(bitmap,0,0,64,64);bitmap.close();
   const pixels=ctx.getImageData(0,0,64,64).data;
   const count=2**Number(z);
   const focus=maplibregl.MercatorCoordinate.fromLngLat(map.getCenter().wrap());
   const center=Number(x)===Math.floor(focus.x*count)&&Number(y)===Math.floor(focus.y*count);
   for(let i=0;i<pixels.length;i+=4){
     if(pixels[i+3]>2&&(frame.max!==9||pixels[i]+pixels[i+1]+pixels[i+2]>30)){
       frame.content++;
       if(center)frame.center=true;
       return;
     }
   }
   if(center)frame.center=false;
 }
 let bytes=0, queue=Promise.resolve(), status={state:"hidden"};
 function discard(frame){
   if(!frame)return;
   frames.delete(frame.id);
   if(map.getLayer(frame.id))map.removeLayer(frame.id);
   if(map.getSource(frame.id))map.removeSource(frame.id);
 }
 maplibregl.addProtocol("easyweather",async ({url},{signal})=>{
   const match=/^easyweather:\/\/(wx-\d+)\/(\d+)\/(\d+)\/(\d+)$/.exec(url);
   const frame=match&&frames.get(match[1]);
   if(!frame)throw new DOMException("Cancelled","AbortError");
   const [,id,z,x,y]=match;
   const tile=frame.radar?"https://tilecache.rainviewer.com"+frame.radar+"/256/"+z+"/"+x+"/"+y+"/2/1_1.png":
     "https://gibs.earthdata.nasa.gov/wmts/epsg3857/best/"+frame.layer+"/default/"+frame.time+
     "/GoogleMapsCompatible_Level"+frame.max+"/"+z+"/"+y+"/"+x+(frame.max===9?".jpeg":".png");
   try{
     const cached=cache.get(tile);
     if(cached){await tileContent(cached,frame,z,x,y);frame.ok++;return {data:cached.slice(0)};}
     if(frame.radar){
       queue=queue.then(async()=>{
         if(signal.aborted||!frames.has(id)||Date.now()<throttle)return;
         await new Promise(done=>setTimeout(done,Math.max(0,lastTile+750-Date.now())));
         if(!signal.aborted)lastTile=Date.now();
       });
       await queue;
       if(Date.now()<throttle)throw Error("HTTP 429");
     }
     if(signal.aborted||!frames.has(id))throw new DOMException("Cancelled","AbortError");
     const res=await fetch(tile,{signal,credentials:"omit"});
     if(frame.radar&&res.status===429)throttle=Date.now()+Math.max(60,Number(res.headers.get("Retry-After"))||60)*1000;
     if(!res.ok||!res.headers.get("Content-Type")?.startsWith("image/"))throw Error("HTTP "+res.status);
     const data=await res.arrayBuffer();
     if(!frames.has(id))throw new DOMException("Cancelled","AbortError");
     if(!cache.has(tile)&&!res.headers.get("Cache-Control")?.includes("no-store")){
       cache.set(tile,data.slice(0));bytes+=data.byteLength;
       while(bytes>12*1024*1024||cache.size>350){const key=cache.keys().next().value;bytes-=cache.get(key).byteLength;cache.delete(key);}
     }
     await tileContent(data,frame,z,x,y);frame.ok++;return {data};
   }catch(e){
     if(!signal.aborted&&e.name!=="AbortError"){frame.bad++;frame.error=e.message;}
     throw e;
   }
 });
 function showWeather(v){
   discard(pending); pending=null;
   if(!v){discard(current);current=null;badge?.remove();cache.clear();bytes=0;return status={state:"hidden"};}
   if(v.radar&&!/^\/v2\/radar\/[0-9a-zA-Z]+$/.test(v.radar))throw Error("雷达帧格式无效");
   const id="wx-"+(++serial);
   const frame={...v,id,max:v.radar?7:v.layer.startsWith("MODIS")?9:6,ok:0,bad:0,content:0,started:Date.now()};
   pending=frame;frames.set(id,frame);
   try{
     map.addSource(id,{type:"raster",tiles:["easyweather://"+id+"/{z}/{x}/{y}"],tileSize:256,maxzoom:frame.max});
     map.addLayer({id,type:"raster",source:id,paint:{"raster-opacity":0.001,"raster-fade-duration":0,"raster-opacity-transition":{duration:0,delay:0}}},
       v.top?undefined:map.getStyle().layers.find(x=>x.type==="symbol")?.id);
     return status={state:"loading",id};
   }catch(e){discard(frame);pending=null;return status={state:"error",error:e.message};}
 }
 function progress(){
   const f=pending;
   if(!f)return status;
   const loaded=map.getSource(f.id)&&map.isSourceLoaded(f.id);
   if(!(loaded&&(f.ok+f.bad))&&Date.now()-f.started<70000)return {...status,ok:f.ok,bad:f.bad};
   pending=null;
   if(!f.radar&&loaded&&f.ok&&!f.bad&&(!f.content||f.center===false)){
     discard(f);
     return status={state:"empty",time:f.time,ok:f.ok,error:"该时次中心区域无卫星影像"};
   }
   if(!loaded||!f.ok||f.bad){
     discard(f);
     return status={state:"error",ok:f.ok,bad:f.bad,error:f.error||"图层超时或无覆盖"};
   }
   map.setPaintProperty(f.id,"raster-opacity",f.alpha);
   discard(current);current=f;
   badge?.remove();badge=document.createElement("div");
   badge.style.cssText="position:absolute;bottom:25px;left:8px;background:#ffffffe8;padding:4px;z-index:3;font-size:12px";
   badge.textContent=f.label+(f.radar&&!f.content?" · 未见回波或无覆盖":"")+" · ";
   if(f.radar){
     const link=document.createElement("a");link.href="https://www.rainviewer.com/";link.target="_blank";link.rel="noopener";link.textContent="Weather data by RainViewer";badge.appendChild(link);
   }else badge.textContent+="NASA GIBS";
   map.getContainer().appendChild(badge);
   return status={state:"ready",id:f.id,ok:f.ok,bad:f.bad,content:f.content,time:f.time};
 }
 const stop=()=>{cover?.remove();cover=null;};
 window.easyWeather=(command,v)=>{
   if(command==="center"){map.easeTo({center:[v.lon,v.lat],zoom:Math.max(8,map.getZoom())});return;}
   if(command==="pick"){
     stop();picked=null;
     const pane=cover=document.createElement("div");
     pane.style.cssText="position:absolute;inset:0;cursor:crosshair;z-index:15";
     pane.onpointerdown=e=>e.stopPropagation();
     pane.onclick=e=>{
       e.stopPropagation();
       const r=pane.getBoundingClientRect(),p=map.unproject([e.clientX-r.left,e.clientY-r.top]).wrap();
       picked=[p.lat,p.lng];stop();
     };
     pane.oncontextmenu=e=>{e.preventDefault();stop();};
     map.getContainer().appendChild(pane);
     setTimeout(()=>{if(cover===pane)stop();},30000);
     return true;
   }
   if(command==="stop")stop();
   if(command==="read")return cover?[]:picked;
   if(command==="pin"){
     marker?.remove();
     if(!v)return;
     const div=document.createElement("div");
     div.style.cssText="pointer-events:none;background:#103d58;color:white;padding:5px 9px;border-radius:5px;border:1px solid white;font:13px Microsoft YaHei";
     div.textContent=v.text;
     marker=new maplibregl.Marker({element:div,anchor:"bottom"}).setLngLat([v.lon,v.lat]).addTo(map);
   }
   if(command==="warnings"){
     const id="weather-official";
     clearTimeout(warningTimer);
     const update=()=>{
       const valid=(v||[]).filter(f=>Date.parse(f.properties.expires)>Date.now());
       if(!valid.length){
         if(map.getLayer(id))map.removeLayer(id);
         if(map.getSource(id))map.removeSource(id);
         return;
       }
       const data={type:"FeatureCollection",features:valid};
       if(map.getSource(id))map.getSource(id).setData(data);
       else{
         map.addSource(id,{type:"geojson",data});
         map.addLayer({id,type:"fill",source:id,paint:{"fill-color":"#e15016","fill-opacity":0.25,"fill-outline-color":"#b63912"}});
       }
       warningTimer=setTimeout(update,Math.min(60000,Math.max(500,Math.min(...valid.map(f=>Date.parse(f.properties.expires)))-Date.now())));
     };
     update();return true;
   }
   if(command==="cloud")return showWeather(v);
   if(command==="progress")return progress();
   if(command==="cancelFrame"){discard(pending);pending=null;return status={state:"cancelled"};}
   if(command==="weatherView"){map.jumpTo(v);return true;}
 };
}
