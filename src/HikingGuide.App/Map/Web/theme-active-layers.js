// Supports the filter expressions emitted by ThemeMapLibreCompiler. Unknown expressions
// remain eligible so this index cannot suppress styles using newer filter semantics.
function predicate(expression, geometry) {
  if (typeof expression === "boolean") return () => expression;
  if (!Array.isArray(expression)) return null;
  const [operator,...args] = expression;
  if (operator === "has" && args.length === 1 && typeof args[0] === "string")
    return tags => Object.hasOwn(tags,args[0]);
  if (operator === "==" && args.length === 2 && typeof args[1] === "string") {
    if (args[0]?.[0] === "geometry-type" && geometry) return () => geometry === args[1];
    const key = args[0]?.[0] === "to-string" && args[0][1]?.[0] === "get" ? args[0][1][1] : null;
    return typeof key === "string" ? tags => String(Object.hasOwn(tags,key) ? tags[key] ?? "" : "") === args[1] : null;
  }
  if (operator === "==" && args.length === 2 && typeof args[1] === "number" &&
      args[0]?.[0] === "coalesce" && args[0][1]?.[0] === "get" && typeof args[0][2] === "number") {
    const key = args[0][1][1], fallback = args[0][2];
    return tags => (tags[key] ?? fallback) === args[1];
  }
  if (operator === "all" || operator === "any" || operator === "!") {
    const tests = args.map(item => predicate(item, geometry));
    if (tests.includes(null)) return null;
    if (operator === "all") return tags => tests.every(test=>test(tags));
    if (operator === "any") return tags => tests.some(test=>test(tags));
    if (tests.length === 1) return tags => !tests[0](tags);
  }
  return null;
}

export function themeFilterMatches(filter,tags,geometry) {
  return predicate(filter,geometry?.replace(/^Multi/,""))?.(tags) ?? null;
}

// A positive condition in an AND chain provides a cheap candidate list. The full
// predicate still runs on those candidates, including all negation and OR branches.
function leadKeys(expression) {
  if (!Array.isArray(expression)) return [];
  if (expression[0] === "all") return expression.slice(1).flatMap(leadKeys);
  if (expression[0] === "any") {
    // A disjunction can narrow candidates only when every branch is an
    // equality on the same field. Missing-field branches still use the full scan.
    const branches = expression.slice(1).map(branch => leadKeys(branch));
    const key = branches[0]?.[0]?.[0];
    if (key && branches.every(branch => branch.length === 1 && branch[0][0] === key &&
        typeof branch[0][1] === "string"))
      return [[key, [...new Set(branches.map(branch => branch[0][1]))]]];
  }
  if (expression[0] === "has" && typeof expression[1] === "string") return [[expression[1]]];
  if (expression[0] === "==" && expression[1]?.[0] === "to-string" &&
    expression[1][1]?.[0] === "get" && typeof expression[1][1][1] === "string" &&
    typeof expression[2] === "string" && expression[2] !== "") return [[expression[1][1][1], expression[2]]];
  return [];
}

const prepared = new WeakMap();
function prepare(theme) {
  if (prepared.has(theme)) return prepared.get(theme);
  const filters = new Map();
  const layers = theme.layers.map(layer=>{
    const id = JSON.stringify(layer.filter);
    if (!filters.has(id)) {
      const test = predicate(layer.filter);
      filters.set(id,{test, leads:test ? leadKeys(layer.filter) : []});
    }
    const filter = filters.get(id);
    const name = layer.pointName && filter.test ? JSON.stringify(layer.layout["text-field"]) : null;
    const specificity = name ? new Set(filter.leads.filter(lead => typeof lead[1] === "string").map(([key]) => key)).size : 0;
    return {layer, filter, name, specificity};
  });
  const plan = {layers, zooms:new Map()};
  prepared.set(theme,plan);
  return plan;
}

export function selectThemeLayers(theme, zoom, readFeatures) {
  const bySource = new Map();
  const active = [];
  const names = [];
  let eligible = 0, features = 0;
  const plan = prepare(theme);
  if (!plan.zooms.has(zoom)) plan.zooms.set(zoom,
    plan.layers.filter(({layer}) => layer.minZoom <= zoom + 1 && layer.maxZoom > zoom - 1));
  for (const entry of plan.zooms.get(zoom)) {
    const {layer, filter, name: nameExpression} = entry;
    eligible++;
    const name = layer.sourceLayer;
    if (!bySource.has(name)) {
      const tags = readFeatures(name).map(feature=>feature.properties || {});
      features += tags.length;
      bySource.set(name,{tags, indexes:new Map(), matches:new Map()});
    }
    const bucket = bySource.get(name);
    if (!bucket.matches.has(filter)) {
      let candidates = bucket.tags;
      for (const [key,value] of filter.leads) {
        if (!bucket.indexes.has(key)) {
          const present = [];
          const values = new Map();
          for (const tags of bucket.tags) {
            if (!Object.hasOwn(tags,key)) continue;
            present.push(tags);
            const text = String(tags[key] ?? "");
            if (!values.has(text)) values.set(text,[]);
            values.get(text).push(tags);
          }
          bucket.indexes.set(key,{present,values, groups:new Map()});
        }
        const index = bucket.indexes.get(key);
        let list;
        if (Array.isArray(value)) {
          const key = JSON.stringify(value);
          list = index.groups.get(key);
          if (!list) {
            const parts = value.map(tag => index.values.get(tag) ?? []);
            if (parts.reduce((count, part) => count + part.length, 0) >= candidates.length) continue;
            list = parts.flat();
            index.groups.set(key,list);
          }
        } else list = value === undefined ? index.present : index.values.get(value) ?? [];
        if (list.length < candidates.length) candidates = list;
        if (!candidates.length) break;
      }
      bucket.matches.set(filter, {
        candidates,
        active: candidates.length > 0 && (!filter.test || candidates.some(filter.test))
      });
    }
    const match = bucket.matches.get(filter);
    if (!match.active) continue;
    active.push(layer);
    if (nameExpression && layer.minZoom <= zoom && zoom < layer.maxZoom)
      names.push({...entry, candidates: match.candidates});
  }
  // Resolve identical caption expressions only for the same point. A linked
  // caption wins over plain text, then exact selectors win over wildcards.
  // For equally specific rules, the later XML instruction takes precedence.
  const winners = new Map();
  const exclusions = new Map();
  names.sort((a,b)=>Number(!!b.layer.linkedName)-Number(!!a.layer.linkedName) ||
    b.specificity-a.specificity || b.layer.order-a.layer.order);
  for (const {layer, filter, name, candidates} of names) {
    for (const tags of candidates) {
      if (!filter.test(tags)) continue;
      if (!winners.has(tags)) winners.set(tags,new Map());
      const byName = winners.get(tags);
      const winner = byName.get(name);
      if (!winner) byName.set(name,layer);
      else {
        if (!exclusions.has(layer)) exclusions.set(layer,new Set());
        exclusions.get(layer).add(winner);
      }
    }
  }
  return {active: active.map(layer=>{
    const blockers = exclusions.get(layer);
    return blockers ? {...layer, filter:["all",layer.filter, ...[...blockers].map(other=>["!",other.filter])]} : layer;
  }),eligible,features};
}
