using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;

namespace HikingGuide.Infrastructure.Maps.Mapsforge;

internal readonly record struct MapsforgePosition(double Longitude, double Latitude);
internal sealed record MapsforgeFeature(Dictionary<string, string> Tags, MapsforgePosition[][] Parts, bool IsPoint);
internal sealed class MapsforgeTileReadException(string message) : IOException(message);

internal sealed class MapsforgeQueryWorker(string javaPath, string binariesDirectory) : IAsyncDisposable
{
    private const int MaximumFeatures = 180_000;
    private const int MaximumVertices = 3_500_000;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly SemaphoreSlim gate = new(1, 1);
    private Process? process;
    private BufferedStream? output;
    private bool disposed;
    private int starts;
    private long peakWorkingSetBytes;
    private int peakHandles;
    private readonly Dictionary<Guid, (string Fingerprint, int Count, DateTimeOffset Retry)> failures = [];
    public object Metrics => new { Starts = Volatile.Read(ref starts), PeakObservedWorkingSetBytes = Interlocked.Read(ref peakWorkingSetBytes),
        PeakObservedHandles = Volatile.Read(ref peakHandles) };

    public async Task<MapsforgeFeature[]> QueryAsync(MapsforgeFile file, int z, int x, int y, CancellationToken token)
    {
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (failures.TryGetValue(file.Id, out var old) && old.Fingerprint == file.Fingerprint &&
                old.Count >= 3 && old.Retry > DateTimeOffset.UtcNow)
                throw new IOException("此 MAP 连续读取失败，已暂停查询。请检查文件后重新验证。");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            var active = EnsureProcess();
            using var stop = timeout.Token.Register(() => Kill(active));
            try
            {
                var features = await Task.Run(() => Query(active, file, z, x, y), timeout.Token).ConfigureAwait(false);
                failures.Remove(file.Id);
                Observe(active);
                return features;
            }
            catch (Exception error) when (error is IOException or InvalidDataException or InvalidOperationException or
                DecoderFallbackException or OperationCanceledException)
            {
                if (error is not MapsforgeTileReadException || timeout.IsCancellationRequested) Release();
                token.ThrowIfCancellationRequested();
                int count = old.Fingerprint == file.Fingerprint ? old.Count + 1 : 1;
                failures[file.Id] = (file.Fingerprint, count, DateTimeOffset.UtcNow.AddMinutes(1));
                if (timeout.IsCancellationRequested) throw new IOException("MAP 查询超时，读取进程已结束。", error);
                throw;
            }
        }
        finally { gate.Release(); }
    }

    private Process EnsureProcess()
    {
        if (process is { HasExited: false } active && output is not null) return active;
        Release();
        string[] libraries = ["MapsforgeWorker.jar", "mapsforge-core-0.25.0.jar",
            "mapsforge-map-0.25.0.jar", "mapsforge-map-reader-0.25.0.jar"];
        if (!File.Exists(javaPath) || libraries.Any(name => !File.Exists(Path.Combine(binariesDirectory, name))))
            throw new IOException("MAP 查询组件缺失，请检查软件目录。");
        var info = new ProcessStartInfo(javaPath)
        {
            CreateNoWindow = true, UseShellExecute = false,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = Utf8
        };
        info.ArgumentList.Add("-Xmx256m");
        info.ArgumentList.Add("-cp");
        info.ArgumentList.Add(string.Join(Path.PathSeparator, libraries.Select(name => Path.Combine(binariesDirectory, name))));
        info.ArgumentList.Add("MapsforgeWorker");
        process = Process.Start(info) ?? throw new IOException("无法启动 MAP 查询进程。");
        Interlocked.Increment(ref starts);
        process.ErrorDataReceived += (_, _) => { }; // The worker reports read warnings in its response.
        process.BeginErrorReadLine();
        output = new BufferedStream(process.StandardOutput.BaseStream, 64 * 1024);
        return process;
    }

    private void Observe(Process active)
    {
        try
        {
            active.Refresh();
            Interlocked.Exchange(ref peakWorkingSetBytes, Math.Max(peakWorkingSetBytes, active.WorkingSet64));
            Volatile.Write(ref peakHandles, Math.Max(peakHandles, active.HandleCount));
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }

    private MapsforgeFeature[] Query(Process active, MapsforgeFile file, int z, int x, int y)
    {
        var path = Convert.ToBase64String(Utf8.GetBytes(file.Path));
        var time = new DateTimeOffset(file.LastWriteUtc).ToUnixTimeMilliseconds();
        active.StandardInput.WriteLine(FormattableString.Invariant($"{file.Id:N}-{file.Fingerprint}\t{z}\t{x}\t{y}\t{path}\t{file.Length}\t{time}"));
        active.StandardInput.Flush();
        using var reader = new BinaryReader(output!, Utf8, leaveOpen: true);
        var pois = ReadInt(reader);
        if (pois == -1) throw new MapsforgeTileReadException("MAP 读取失败：" + ReadText(reader));
        var ways = ReadInt(reader);
        if (pois < 0 || ways < 0 || (long)pois + ways > MaximumFeatures) throw new InvalidDataException("MAP 响应要素数量无效。");
        var result = new MapsforgeFeature[pois + ways];
        long vertices = pois;
        int tagBudget = 24_000_000;
        for (int i = 0; i < result.Length; i++)
        {
            int tagCount = ReadInt(reader);
            if (tagCount is < 0 or > 32) throw new InvalidDataException("MAP 响应标签数量无效。");
            var tags = new Dictionary<string, string>(tagCount, StringComparer.Ordinal);
            for (int j = 0; j < tagCount; j++)
            {
                string key = ReadText(reader), value = ReadText(reader);
                tagBudget -= 8 + 3 * (key.Length + value.Length);
                if (tagBudget < 0) throw new InvalidDataException("MAP 响应标签超出限制。");
                tags[key] = value;
            }
            if (i < pois)
            {
                result[i] = new(tags, [[ReadPosition(reader)]], true);
                continue;
            }
            int partCount = ReadInt(reader);
            if (partCount is < 1 or > 32_767) throw new InvalidDataException("MAP 响应几何分段数量无效。");
            var parts = new MapsforgePosition[partCount][];
            for (int part = 0; part < partCount; part++)
            {
                int count = ReadInt(reader);
                if (count < 2 || (vertices += count) > MaximumVertices)
                    throw new InvalidDataException("MAP 响应几何顶点数量无效。");
                var points = new MapsforgePosition[count];
                for (int j = 0; j < count; j++) points[j] = ReadPosition(reader);
                parts[part] = points;
            }
            result[i] = new(tags, parts, false);
        }
        return result;
    }

    private static string ReadText(BinaryReader reader)
    {
        int length = ReadInt(reader);
        if (length is < 0 or > 1_048_576) throw new InvalidDataException("MAP 响应文字大小无效。");
        var bytes = reader.ReadBytes(length);
        if (bytes.Length != length) throw new EndOfStreamException();
        return Utf8.GetString(bytes);
    }

    private static MapsforgePosition ReadPosition(BinaryReader reader)
    {
        Span<byte> bytes = stackalloc byte[16];
        reader.BaseStream.ReadExactly(bytes);
        var lon = BinaryPrimitives.ReadDoubleBigEndian(bytes);
        var lat = BinaryPrimitives.ReadDoubleBigEndian(bytes[8..]);
        if (!double.IsFinite(lon) || !double.IsFinite(lat) || Math.Abs(lon) > 180 || Math.Abs(lat) > 90)
            throw new InvalidDataException("MAP 响应坐标无效。");
        return new(lon, lat);
    }

    private static int ReadInt(BinaryReader reader)
    {
        Span<byte> bytes = stackalloc byte[4];
        reader.BaseStream.ReadExactly(bytes);
        return BinaryPrimitives.ReadInt32BigEndian(bytes);
    }

    private static void Kill(Process active)
    {
        try { if (!active.HasExited) active.Kill(); }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
    }

    private void Release()
    {
        if (process is not { } active) return;
        Kill(active);
        output?.Dispose();
        active.Dispose();
        output = null;
        process = null;
    }

    public async Task ReleaseIdleAsync(Func<bool> stillIdle)
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try { if (!disposed && stillIdle()) Release(); }
        finally { gate.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try { disposed = true; Release(); }
        finally { gate.Release(); }
    }
}
