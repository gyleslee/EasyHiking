import java.io.*;
import java.nio.charset.StandardCharsets;
import java.nio.file.*;
import java.util.*;
import java.util.logging.*;
import org.mapsforge.core.model.*;
import org.mapsforge.map.datastore.*;
import org.mapsforge.map.reader.MapFile;

public final class MapsforgeWorker {
    private static final int FILE_LIMIT = 4;
    private static final int FEATURE_LIMIT = 180_000;
    private static final long VERTEX_LIMIT = 3_500_000;
    private record OpenMap(Path path, long bytes, long modified, MapFile file) {}
    private final LinkedHashMap<String, OpenMap> maps = new LinkedHashMap<>(8, .75f, true);
    private String readWarning;

    public static void main(String[] args) throws IOException {
        new MapsforgeWorker().serve();
    }

    private void serve() throws IOException {
        Logger logger = Logger.getLogger("org.mapsforge.map.reader");
        logger.addHandler(new Handler() {
            @Override public void publish(LogRecord entry) {
                if (entry.getLevel().intValue() >= Level.WARNING.intValue()) readWarning = entry.getMessage();
            }
            @Override public void flush() {}
            @Override public void close() {}
        });
        try (var input = new BufferedReader(new InputStreamReader(System.in, StandardCharsets.UTF_8));
             var output = new DataOutputStream(new BufferedOutputStream(System.out, 65536))) {
            for (String line; (line = input.readLine()) != null;) {
                try {
                    String[] args = line.split("\t");
                    if (args.length != 7) throw new IOException("Malformed request");
                    int z = Integer.parseInt(args[1]), x = Integer.parseInt(args[2]), y = Integer.parseInt(args[3]);
                    if (z < 0 || z > 22 || x < 0 || y < 0 || x >= (1 << z) || y >= (1 << z))
                        throw new IOException("Invalid tile");
                    Path path = Path.of(new String(Base64.getDecoder().decode(args[4]), StandardCharsets.UTF_8));
                    long bytes = Long.parseLong(args[5]), modified = Long.parseLong(args[6]);
                    MapFile file = open(args[0], path, bytes, modified);
                    readWarning = null;
                    MapReadResult result = file.readMapData(new Tile(x, y, (byte)z, 256));
                    if (result == null || readWarning != null)
                        throw new IOException(readWarning == null ? "Tile read failed" : readWarning);
                    validateBudget(result);
                    output.writeInt(result.pois.size());
                    output.writeInt(result.ways.size());
                    for (var poi : result.pois) {
                        writeTags(output, poi.tags, poi.layer);
                        writePoint(output, poi.position);
                    }
                    for (var way : result.ways) {
                        writeTags(output, way.tags, way.layer);
                        output.writeInt(way.latLongs.length);
                        for (var ring : way.latLongs) {
                            output.writeInt(ring.length);
                            for (var point : ring) writePoint(output, point);
                        }
                    }
                } catch (IOException | RuntimeException error) {
                    if (error instanceof EOFException) throw error;
                    output.writeInt(-1);
                    writeText(output, error.toString());
                }
                output.flush();
            }
        } finally {
            for (var value : maps.values()) value.file.close();
            maps.clear();
        }
    }

    private MapFile open(String id, Path path, long bytes, long modified) throws IOException {
        long timestamp = Files.getLastModifiedTime(path).toMillis();
        if (Files.size(path) != bytes || timestamp != modified) {
            var stale = maps.remove(id);
            if (stale != null) stale.file.close();
            throw new IOException("MAP has changed; verify it again");
        }
        var previous = maps.get(id);
        if (previous != null && previous.path.equals(path) && previous.bytes == bytes && previous.modified == modified)
            return previous.file;
        if (previous != null) {
            maps.remove(id);
            previous.file.close();
        }
        if (maps.size() == FILE_LIMIT) maps.pollFirstEntry().getValue().file.close();
        MapFile file = new MapFile(path.toFile(), "zh");
        maps.put(id, new OpenMap(path, bytes, modified, file));
        return file;
    }

    private static void validateBudget(MapReadResult data) throws IOException {
        if ((long)data.pois.size() + data.ways.size() > FEATURE_LIMIT)
            throw new IOException("Tile feature count exceeds the request budget");
        long vertices = data.pois.size(), tagBytes = 0;
        for (var poi : data.pois) tagBytes += tagBytes(poi.tags);
        for (var way : data.ways) {
            tagBytes += tagBytes(way.tags);
            for (var ring : way.latLongs) vertices += ring.length;
            if (vertices > VERTEX_LIMIT || tagBytes > 24_000_000)
                throw new IOException("Tile geometry or tags exceed the request budget");
        }
        if (tagBytes > 24_000_000) throw new IOException("Tile tags exceed the request budget");
    }

    private static long tagBytes(List<Tag> tags) {
        long bytes = 0;
        for (var tag : tags) bytes += 8L + 3L * (tag.key.length() + (tag.value == null ? 0 : tag.value.length()));
        return bytes;
    }

    private static void writePoint(DataOutputStream output, LatLong point) throws IOException {
        output.writeDouble(point.longitude);
        output.writeDouble(point.latitude);
    }

    private static void writeTags(DataOutputStream output, List<Tag> tags, int layer) throws IOException {
        output.writeInt(tags.size() + 1);
        for (var tag : tags) {
            writeText(output, tag.key);
            writeText(output, tag.value == null ? "" : tag.value);
        }
        writeText(output, "layer");
        writeText(output, Integer.toString(layer - 5));
    }

    private static void writeText(DataOutputStream output, String value) throws IOException {
        byte[] bytes = value.getBytes(StandardCharsets.UTF_8);
        output.writeInt(bytes.length);
        output.write(bytes);
    }
}
