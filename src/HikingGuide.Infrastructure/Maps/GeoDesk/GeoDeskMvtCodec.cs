using System.Globalization;
using System.Text.Json;
using HikingGuide.Infrastructure.Maps.Themes;
using HikingGuide.Application.Maps;
using NetTopologySuite.Geometries;
using NetTopologySuite.Geometries.Utilities;
using NetTopologySuite.Operation.Overlay;
using NetTopologySuite.Operation.OverlayNG;
using NetTopologySuite.Simplify;
using Proto = HikingGuide.Infrastructure.Maps.OsmRoadVectorTile.Proto;

namespace HikingGuide.Infrastructure.Maps.GeoDesk;

public readonly record struct GeoDeskTile(int Z, int X, int Y)
{
    public const int Extent = 4096;
    public const int Buffer = 96;
    public bool IsValid => Z is >= 0 and <= 14 && X >= 0 && Y >= 0 && X < (1 << Z) && Y < (1 << Z);
    internal bool IsMapsforgeValid => Z is >= 0 and <= 22 && X >= 0 && Y >= 0 && X < (1 << Z) && Y < (1 << Z);
    private int Scale => 1 << Z;
    private double Longitude(double x) => x / Scale * 360 - 180;
    private double Latitude(double y) => Math.Atan(Math.Sinh(Math.PI * (1 - 2 * y / Scale))) * 180 / Math.PI;
    public VectorCoverage Bounds => new(Math.Max(-180, Longitude(X - Buffer / (double)Extent)),
        Latitude(Y + 1 + Buffer / (double)Extent), Math.Min(180, Longitude(X + 1 + Buffer / (double)Extent)),
        Latitude(Y - Buffer / (double)Extent));
    public Coordinate Project(double lon, double lat)
    {
        var radians = Math.Clamp(lat, -85.05112878, 85.05112878) * Math.PI / 180;
        return new(((lon + 180) / 360 * Scale - X) * Extent,
            ((1 - Math.Asinh(Math.Tan(radians)) / Math.PI) * .5 * Scale - Y) * Extent);
    }
}

public sealed record GeoDeskMvtInput(Guid SourceId, JsonElement Feature, string? MapsforgeLayer = null,
    bool HasOsmId = true)
{
    internal Geometry? PreparedGeometry { get; init; }
    internal JsonElement PreparedTags { get; init; }
    internal string? PreparedId { get; init; }
}
public sealed record GeoDeskMvtResult(byte[] Bytes, int Encoded, int Invalid, int Combined);

public static class GeoDeskMvtCodec
{
    private static readonly GeometryFactory Factory = new();
    private static readonly Envelope ClipBounds = new(
        -GeoDeskTile.Buffer, GeoDeskTile.Extent + GeoDeskTile.Buffer,
        -GeoDeskTile.Buffer, GeoDeskTile.Extent + GeoDeskTile.Buffer);
    private static readonly Geometry Clip = Factory.ToGeometry(ClipBounds);

    public static GeoDeskMvtResult Encode(GeoDeskTile tile, IEnumerable<GeoDeskMvtInput> input, CancellationToken token,
        bool mapsforge = false)
    {
        if (!(mapsforge ? tile.IsMapsforgeValid : tile.IsValid)) throw new ArgumentOutOfRangeException(nameof(tile));
        var features = new Dictionary<(string Layer, string Id), Item>();
        int invalid = 0, combined = 0;
        foreach (var item in input)
        {
            token.ThrowIfCancellationRequested();
            var feature = item.Feature;
            try
            {
                var id = item.PreparedId ?? feature.GetProperty("id").GetString()!;
                var properties = item.PreparedId is not null ? item.PreparedTags : feature.GetProperty("properties");
                var geometry = item.PreparedGeometry ?? ReadGeometry(feature.GetProperty("geometry"), tile);
                if (geometry is null || geometry.IsEmpty) continue;
                if (geometry.Dimension == Dimension.Surface &&
                    properties.TryGetProperty("boundary", out var boundary) && boundary.ToString() == "administrative" &&
                    properties.TryGetProperty("admin_level", out var adminLevel) && adminLevel.ToString() == "5" &&
                    (properties.TryGetProperty("name", out _) || properties.TryGetProperty("name:zh", out _)))
                {
                    var label = geometry.InteriorPoint;
                    if (!label.IsEmpty && ClipBounds.Contains(label.Coordinate))
                        features.TryAdd(("city_admin_labels", id),
                            new(0, label, properties, item.SourceId, item.HasOsmId, false));
                }
                var classification = item.MapsforgeLayer is { } layer
                    ? (Layer: layer, Dimension: (int)geometry.Dimension) : Classify(properties, geometry);
                if (classification is not { } kind) continue;
                bool closed = geometry is LineString { IsClosed: true } or MultiLineString { IsClosed: true } ||
                    geometry.Dimension == Dimension.Surface;
                geometry = SameDimension(geometry, kind.Dimension, kind.Layer == "boundaries");
                var bounds = geometry.EnvelopeInternal;
                if (geometry.IsEmpty || !bounds.Intersects(ClipBounds)) continue;
                if (kind.Dimension == 2 && !geometry.IsValid)
                {
                    geometry = GeometryFixer.Fix(geometry);
                    if (mapsforge) bounds = geometry.EnvelopeInternal;
                }
                // The bounds check already completely clips a single point.
                if (geometry is not Point && (!mapsforge || !ClipBounds.Contains(bounds)))
                    geometry = OverlayNGRobust.Overlay(geometry, Clip, SpatialFunction.Intersection);
                geometry = SameDimension(geometry, kind.Dimension);
                if (geometry.IsEmpty) continue;
                var key = (kind.Layer, id);
                if (features.TryGetValue(key, out var previous))
                {
                    // Keep the highest priority properties. Lower-priority copies can
                    // supply missing geometry across extract boundaries.
                    if (kind.Dimension != 0 && !previous.Geometry.EqualsExact(geometry))
                    {
                        var merged = OverlayNGRobust.Overlay(previous.Geometry, geometry, SpatialFunction.Union);
                        features[key] = previous with { Geometry = SameDimension(merged, kind.Dimension) };
                        combined++;
                    }
                    continue;
                }
                features.Add(key, new(kind.Dimension, geometry, properties, item.SourceId, item.HasOsmId, closed));
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or TopologyException or JsonException)
            {
                invalid++;
            }
        }

        var output = new Proto();
        int encoded = 0;
        double tolerance = tile.Z < 10 ? 6 : tile.Z < 14 ? 2 : .6;
        foreach (var layer in features.GroupBy(pair => pair.Key.Layer))
        {
            var message = new Proto();
            message.Text(1, layer.Key);
            var keys = new Dictionary<string, uint>(StringComparer.Ordinal);
            var values = new Dictionary<(string Text, bool Number), uint>();
            ulong featureIndex = 0;
            foreach (var pair in layer)
            {
                token.ThrowIfCancellationRequested();
                var item = pair.Value;
                var simplified = item.Dimension == 0 || item.Geometry is LineString { NumPoints: <= 2 }
                    ? item.Geometry : mapsforge && item.Geometry is LineString
                    ? DouglasPeuckerSimplifier.Simplify(item.Geometry, tolerance)
                    : TopologyPreservingSimplifier.Simplify(item.Geometry, tolerance);
                var commands = GeometryCommands(simplified, item.Dimension);
                if (commands.Count == 0) continue;
                var tags = new List<uint>();
                void Add(string name, string value, bool number = false)
                {
                    if (!keys.TryGetValue(name, out var ki)) keys.Add(name, ki = (uint)keys.Count);
                    if (!values.TryGetValue((value, number), out var vi)) values.Add((value, number), vi = (uint)values.Count);
                    tags.Add(ki);
                    tags.Add(vi);
                }
                Add(item.HasOsmId ? "osm_id" : "map_feature_id", pair.Key.Id);
                Add("source_id", item.SourceId.ToString("N"));
                if (item.Closed) Add(LocusMapDisplayProfile.ClosedField, "1", true);
                Add(LocusMapDisplayProfile.ZoomField, LocusMapDisplayProfile.MinimumZoom(layer.Key, item.Properties, item.Dimension == 0).ToString(CultureInfo.InvariantCulture), true);
                foreach (var property in item.Properties.EnumerateObject())
                {
                    if (property.Name is "osm_id" or "source_id" or LocusMapDisplayProfile.ZoomField or LocusMapDisplayProfile.ClosedField) continue;
                    if (property.Value.ValueKind == JsonValueKind.String) Add(property.Name, property.Value.GetString()!);
                    else if (property.Value.ValueKind == JsonValueKind.Number) Add(property.Name, property.Value.GetRawText(), true);
                }
                var feature = new Proto();
                feature.UInt(1, ++featureIndex);
                feature.Packed(2, tags);
                feature.UInt(3, (uint)item.Dimension + 1);
                feature.Packed(4, commands);
                message.Message(2, feature);
                encoded++;
            }
            if (featureIndex == 0) continue;
            foreach (var key in keys.Keys) message.Text(3, key);
            foreach (var (value, number) in values.Keys)
            {
                var v = new Proto();
                if (number) v.Double(3, double.Parse(value, CultureInfo.InvariantCulture));
                else v.Text(1, value);
                message.Message(4, v);
            }
            message.UInt(5, GeoDeskTile.Extent);
            message.UInt(15, 2);
            output.Message(3, message);
        }
        return new(output.Bytes(), encoded, invalid, combined);
    }

    private static (string Layer, int Dimension)? Classify(JsonElement properties, Geometry geometry)
    {
        bool Has(string key) => properties.TryGetProperty(key, out _);
        string? Tag(string key) => properties.TryGetProperty(key, out var value) ? value.ToString() : null;
        if (geometry.Dimension == Dimension.Point)
            return (Has("place") ? "places" : "pois", 0);
        if (geometry.Dimension == Dimension.Curve && (Has("contour_ext") || Has("contour")))
            return ("contours", 1);
        if (Tag("route") is "hiking" or "foot" or "walking" or "ferry" || Tag("route_hiking") == "yes" ||
            Tag("type") == "route" && Has("route")) return ("routes", 1);
        if (Has("boundary")) return ("boundaries", 1);
        if (geometry.Dimension == Dimension.Surface)
        {
            if (Has("building") || Has("building:part")) return ("buildings", 2);
            if (Tag("natural") is "water" or "bay" || Has("water") ||
                Tag("waterway") is "riverbank" || Tag("landuse") is "reservoir" or "basin") return ("water", 2);
            if (Tag("landuse") is "forest" or "meadow" or "grass" || Has("natural") || Has("landcover")) return ("landcover", 2);
            if (Has("landuse") || Has("leisure") || properties.EnumerateObject()
                    .Any(tag => LocusMapDisplayProfile.IsSymbolWayKey(tag.Name))) return ("landuse", 2);
            return null;
        }
        if (geometry.Dimension == Dimension.Curve)
        {
            if (Has("highway") || Has("railway") || Has("tracknet")) return ("roads", 1);
            if (Has("waterway")) return ("waterways", 1);
            if (Has("natural") || properties.EnumerateObject().Any(tag => LocusMapDisplayProfile.IsSymbolWayKey(tag.Name)))
                return ("map_lines", 1);
            return null;
        }
        return null;
    }

    public static Geometry? ReadWgs84Geometry(JsonElement json) =>
        ReadGeometry(json, static (longitude, latitude) => new Coordinate(longitude, latitude));

    private static Geometry? ReadGeometry(JsonElement json, GeoDeskTile tile) =>
        ReadGeometry(json, tile.Project);

    private static Geometry? ReadGeometry(JsonElement json, Func<double, double, Coordinate> project)
    {
        if (json.ValueKind != JsonValueKind.Object) return null;
        var type = json.GetProperty("type").GetString();
        if (type == "GeometryCollection")
            return Factory.CreateGeometryCollection(json.GetProperty("geometries").EnumerateArray()
                .Select(child => ReadGeometry(child, project)).OfType<Geometry>().ToArray());
        var coords = json.GetProperty("coordinates");
        Coordinate CoordinateOf(JsonElement point) => project(point[0].GetDouble(), point[1].GetDouble());
        Coordinate[] CoordinatesOf(JsonElement points) => points.EnumerateArray().Select(CoordinateOf).ToArray();
        Polygon PolygonOf(JsonElement rings)
        {
            var items = rings.EnumerateArray().Select(ring => Factory.CreateLinearRing(CoordinatesOf(ring))).ToArray();
            return items.Length == 0 ? Factory.CreatePolygon() : Factory.CreatePolygon(items[0], items[1..]);
        }
        return type switch
        {
            "Point" => Factory.CreatePoint(CoordinateOf(coords)),
            "MultiPoint" => Factory.CreateMultiPointFromCoords(CoordinatesOf(coords)),
            "LineString" => Factory.CreateLineString(CoordinatesOf(coords)),
            "MultiLineString" => Factory.CreateMultiLineString(coords.EnumerateArray().Select(line => Factory.CreateLineString(CoordinatesOf(line))).ToArray()),
            "Polygon" => PolygonOf(coords),
            "MultiPolygon" => Factory.CreateMultiPolygon(coords.EnumerateArray().Select(PolygonOf).ToArray()),
            _ => null
        };
    }

    private static Geometry SameDimension(Geometry geometry, int dimension, bool polygonBoundary = false)
    {
        if (geometry is not GeometryCollection && !(polygonBoundary && geometry is Polygon) &&
            (int)geometry.Dimension == dimension && !geometry.IsEmpty) return geometry;
        var parts = new List<Geometry>();
        void Add(Geometry item)
        {
            if (item is GeometryCollection)
                for (int i = 0; i < item.NumGeometries; i++) Add(item.GetGeometryN(i));
            else if (polygonBoundary && item is Polygon polygon) Add(polygon.Boundary);
            else if ((int)item.Dimension == dimension && !item.IsEmpty) parts.Add(item);
        }
        Add(geometry);
        return Factory.BuildGeometry(parts);
    }

    private static List<uint> GeometryCommands(Geometry geometry, int dimension)
    {
        var commands = new List<uint>();
        int x = 0, y = 0;
        static uint Zig(int value) => unchecked((uint)((value << 1) ^ (value >> 31)));
        static (int X, int Y) Round(double x, double y) => ((int)Math.Round(x), (int)Math.Round(y));
        void Add((int X, int Y) point)
        {
            commands.Add(Zig(point.X - x)); commands.Add(Zig(point.Y - y));
            x = point.X;
            y = point.Y;
        }
        void Path(CoordinateSequence points, bool? shell)
        {
            var rounded = new List<(int X, int Y)>(points.Count);
            for (int i = 0; i < points.Count; i++)
            {
                var point = Round(points.GetX(i), points.GetY(i));
                if (rounded.Count == 0 || point != rounded[^1]) rounded.Add(point);
            }
            if (shell.HasValue && rounded.Count > 1 && rounded[0] == rounded[^1]) rounded.RemoveAt(rounded.Count - 1);
            if (rounded.Count < (shell.HasValue ? 3 : 2)) return;
            if (shell.HasValue)
            {
                long area2 = 0;
                for (int i = 0; i < rounded.Count; i++)
                {
                    var p = rounded[i];
                    var q = rounded[(i + 1) % rounded.Count];
                    area2 += (long)p.X * q.Y - (long)q.X * p.Y;
                }
                if (area2 == 0) return;
                if ((area2 > 0) != shell.Value) rounded.Reverse();
            }
            commands.Add(9);
            Add(rounded[0]);
            commands.Add((uint)((rounded.Count - 1) * 8 + 2));
            for (int i = 1; i < rounded.Count; i++) Add(rounded[i]);
            if (shell.HasValue) commands.Add(15);
        }
        void Walk(Geometry item)
        {
            if (item is GeometryCollection)
                for (int i = 0; i < item.NumGeometries; i++) Walk(item.GetGeometryN(i));
            else if (item is Point point && dimension == 0 && !point.IsEmpty)
            {
                commands.Add(9);
                Add(Round(point.X, point.Y));
            }
            else if (item is LineString line && dimension == 1) Path(line.CoordinateSequence, null);
            else if (item is Polygon polygon && dimension == 2)
            {
                int before = commands.Count;
                Path(polygon.ExteriorRing.CoordinateSequence, true);
                if (commands.Count != before)
                    for (int i = 0; i < polygon.NumInteriorRings; i++) Path(polygon.GetInteriorRingN(i).CoordinateSequence, false);
            }
        }
        Walk(geometry);
        return commands;
    }
    private sealed record Item(int Dimension, Geometry Geometry, JsonElement Properties, Guid SourceId, bool HasOsmId, bool Closed);
}
