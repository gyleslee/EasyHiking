// MapLibre 6 passes source-adjusted zoom and Mercator distances. Keep the
// same native detail across the foreground and the mountain behind it.
// Beyond four camera ranges, coarsen progressively to bound horizon work.
export function roadTileZoom(zoom, horizontal, height, centerDistance, nativeMax) {
  const level = Math.min(Math.floor(zoom), nativeMax);
  const distance = Math.hypot(horizontal, height);
  if (!(centerDistance > 0) || distance <= 4 * centerDistance) return Math.floor(zoom);
  return Math.max(0, level - Math.floor(Math.log2(distance / (2 * centerDistance))));
}

export function keepRoadDetail(map, id) {
  const source = map.getSource(id);
  if (!source || source.type !== 'vector') return;
  source.calculateTileZoom = (z, x, h, d) => roadTileZoom(z, x, h, d, source.maxzoom ?? 22);
}
