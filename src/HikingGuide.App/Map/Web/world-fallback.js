const oceanId = "world-fallback-ocean";
export const worldOverviewSource = "world-fallback-countries";
const overviewId = worldOverviewSource;
const borderId = overviewId + "-borders";
const nameId = overviewId + "-names";
const provinceBorderId = overviewId + "-province-borders";
const provinceNameId = "world-fallback-province-names";
const cityBorderId = overviewId + "-city-borders";
const cityNameId = overviewId + "-city-names";
const provinceZoom = 4;
const cityZoom = 5;
// Label positions are placed for readability in the national overview.
const chinaProvinces = [
  ["北京","京",116.4,40.3], ["天津","津",117.7,38.9], ["河北","冀",115.3,38.0],
  ["山西","晋",112.4,37.5], ["内蒙古","蒙",111.0,43.0], ["辽宁","辽",123.1,41.2],
  ["吉林","吉",126.5,43.7], ["黑龙江","黑",128.3,47.3], ["上海","沪",121.6,31.3],
  ["江苏","苏",119.5,33.7], ["浙江","浙",120.0,29.3], ["安徽","皖",117.2,32.1],
  ["福建","闽",118.0,26.3], ["江西","赣",115.8,27.5], ["山东","鲁",118.1,36.3],
  ["河南","豫",113.7,34.0], ["湖北","鄂",112.4,31.1], ["湖南","湘",111.7,27.5],
  ["广东","粤",113.4,23.5], ["广西","桂",108.8,23.8], ["海南","琼",109.8,19.2],
  ["重庆","渝",107.8,29.9], ["四川","川",102.8,30.3], ["贵州","黔",106.6,26.8],
  ["云南","滇",101.5,24.6], ["西藏","藏",88.4,31.5], ["陕西","陕",109.0,35.5],
  ["甘肃","甘",103.9,37.4], ["青海","青",96.0,35.7], ["宁夏","宁",106.0,37.0],
  ["新疆","新",86.3,42.1], ["台湾","台",121.0,23.7], ["香港","港",114.17,22.32],
  ["澳门","澳",113.55,22.16]
];
// Sea fill belongs underneath boundary strokes and labels, including coastal labels.
export const worldFallbackLayers = [oceanId, cityBorderId, provinceBorderId, borderId, cityNameId, provinceNameId, nameId];
export const worldFallbackAttribution = "OpenFreeMap · © OpenMapTiles · © OpenStreetMap contributors · Natural Earth";

let oceanData;
async function readOcean() {
  // Natural Earth v5.1.1, 1:10m ocean polygons, public domain.
  const response = await fetch(new URL("./natural-earth-ocean-10m.geojson.gz", import.meta.url));
  if (!response.ok || !response.body) throw new Error("无法读取内置海洋数据");
  // Give the worker a URL instead of retaining a second full coordinate tree in the UI.
  const body = new Response(response.body.pipeThrough(new DecompressionStream("gzip")));
  return URL.createObjectURL(await body.blob());
}

export function configureWorldFallback(map, base) {
  if (!base?.offlineBase || !base.visible) {
    for (const id of worldFallbackLayers) if (map.getLayer(id)) map.removeLayer(id);
    for (const id of [overviewId, oceanId, provinceNameId]) if (map.getSource(id)) map.removeSource(id);
    oceanData?.then(url => URL.revokeObjectURL(url), () => {});
    oceanData = undefined;
    return;
  }

  if (!map.getSource(overviewId)) {
    map.addSource(overviewId, {type:"vector", url:"https://tiles.openfreemap.org/planet", maxzoom:7});
    map.addLayer({id:borderId, source:overviewId, "source-layer":"boundary", type:"line",
      filter:["all", ["==", ["to-number", ["get","admin_level"], 0], 2],
        ["!=", ["to-number", ["get","maritime"], 0], 1]],
      paint:{"line-color":"#555555", "line-width":1.2, "line-dasharray":[4,2]}});
    map.addLayer({id:nameId, source:overviewId, "source-layer":"place", type:"symbol",
      filter:["==", ["get","class"], "country"],
      layout:{"text-field":["coalesce", ["get","name:zh"], ["get","name"], ""], "text-size":13},
      paint:{"text-color":"#454244", "text-halo-color":"#fffdf8", "text-halo-width":1}});
  }

  const usesDefaultTheme = base.theme?.name === "默认主题" ||
    base.offline?.some(member => member.theme?.name === "默认主题");
  if (usesDefaultTheme && !map.getLayer(provinceNameId)) {
    map.addLayer({id:cityBorderId, source:overviewId, "source-layer":"boundary", type:"line",
      minzoom:cityZoom, maxzoom:8,
      filter:["all", ["==", ["to-number", ["get","admin_level"], 0], 5],
        ["!=", ["to-number", ["get","maritime"], 0], 1]],
      paint:{"line-color":"#7b7b7b", "line-width":0.8, "line-dasharray":[4,3]}});
    map.addLayer({id:provinceBorderId, source:overviewId, "source-layer":"boundary", type:"line",
      minzoom:provinceZoom, maxzoom:8,
      filter:["all", ["==", ["to-number", ["get","admin_level"], 0], 4],
        ["!=", ["to-number", ["get","maritime"], 0], 1]],
      layout:{"line-join":"round"}, paint:{"line-color":"#176d68", "line-width":3.2}});
    map.addLayer({id:cityNameId, source:overviewId, "source-layer":"place", type:"symbol",
      minzoom:6, maxzoom:8,
      filter:["==", ["get","class"], "city"],
      layout:{"text-field":["coalesce", ["get","name:zh"], ["get","name"], ""],
        "text-size":11, "text-padding":3, "symbol-sort-key":["coalesce", ["get","rank"], 99]},
      paint:{"text-color":"#555555", "text-halo-color":"#fffdf8", "text-halo-width":1}});
    map.addSource(provinceNameId, {type:"geojson", data:{type:"FeatureCollection",
      features:chinaProvinces.map(([name, abbreviation, lng, lat]) => ({
        type:"Feature", properties:{label:`${name}（${abbreviation}）`},
        geometry:{type:"Point", coordinates:[lng,lat]}
      }))}});
    map.addLayer({id:provinceNameId, source:provinceNameId, type:"symbol", minzoom:provinceZoom,
      layout:{"text-field":["get","label"], "text-size":12, "text-padding":2},
      paint:{"text-color":"#454545", "text-halo-color":"#fffdf8", "text-halo-width":1.2}});
  } else if (!usesDefaultTheme && map.getLayer(provinceNameId)) {
    map.removeLayer(provinceNameId);
    map.removeSource(provinceNameId);
    map.removeLayer(provinceBorderId);
    map.removeLayer(cityNameId);
    map.removeLayer(cityBorderId);
  }

  if (!map.getSource(oceanId)) {
    map.addSource(oceanId, {type:"geojson", data:{type:"FeatureCollection", features:[]}, maxzoom:9});
    map.addLayer({id:oceanId, source:oceanId, type:"fill",
      paint:{"fill-color":"#9acae4", "fill-antialias":false}});
    const source = map.getSource(oceanId);
    oceanData ??= readOcean();
    const current = oceanData;
    current.then(data => {
      if (map.getSource(oceanId) === source) source.setData(data);
    }).catch(error => {
      if (oceanData === current) oceanData = undefined;
      console.warn("Natural Earth 海洋数据加载失败", error);
    });
  }
}
