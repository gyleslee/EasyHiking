using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using HikingGuide.Application.Maps;

namespace HikingGuide.Infrastructure.Maps.GeoDesk;

public sealed record GeoDeskQueryResult(IReadOnlyList<JsonElement> Features, bool Limited);
internal sealed class GeoDeskQueryTimeoutException(string message, Exception inner) : IOException(message, inner);
public sealed class GeoDeskQueryWorker(string executable) : IAsyncDisposable
{
    public static string DefaultExecutable => Path.Combine(AppContext.BaseDirectory, "GeoDesk", "EasyHikingGeoDeskWorker.exe");
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<Guid, (string File, long Stamp, long Length)> _open = [];
    private readonly Dictionary<(Guid Id, string File, long Stamp, long Length), int> _failures = [];
    private readonly LinkedList<Guid> _order = [];
    private readonly CancellationTokenSource _lifetime = new();
    private Process? _process;
    private uint _requestId;
    private bool _disposed;

    public int Starts { get; private set; }
    public int? ProcessId => _process?.Id;

    public async Task<GeoDeskQueryResult> QueryAsync(PbfMapSource source, VectorCoverage area,
        string query, int featureLimit, CancellationToken token, bool includeRouteMembers = false,
        bool includeRoutingNodes = false, bool allowSpatialRetry = false)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime.Token);
        token = linked.Token;
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var file = new FileInfo(source.DatabasePath ?? throw new IOException("GOL 数据源尚未构建。"));
            if (!file.Exists) throw new IOException($"GOL 文件缺失或无法访问：{source.DisplayName}。");
            var current = (File: file.FullName, Stamp: file.LastWriteTimeUtc.Ticks, Length: file.Length);
            var key = (source.Id, current.File, current.Stamp, current.Length);
            if (_failures.GetValueOrDefault(key) >= 2)
                throw new IOException($"已隔离反复导致查询服务异常的数据源：{source.DisplayName}。请重新构建或换用已校验的 GOL。");
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(allowSpatialRetry ? 30 : 15));
            var accepted = false;
            try
            {
                await EnsureProcessAsync(deadline.Token).ConfigureAwait(false);
                accepted = true;
                if (_open.TryGetValue(source.Id, out var previous) && previous != current)
                    await CloseSourceAsync(source.Id, deadline.Token).ConfigureAwait(false);
                if (!_open.ContainsKey(source.Id))
                {
                    while (_open.Count >= 4)
                        await CloseSourceAsync(_order.First!.Value, deadline.Token).ConfigureAwait(false);
                    await ExchangeAsync(1, Encoding.UTF8.GetBytes(source.Id.ToString("N") + current.File),
                        deadline.Token).ConfigureAwait(false);
                    _open.Add(source.Id, current);
                }
                _order.Remove(source.Id);
                _order.AddLast(source.Id);

                byte[] queryBytes = Encoding.UTF8.GetBytes(query);
                var request = new byte[68 + queryBytes.Length];
                Encoding.ASCII.GetBytes(source.Id.ToString("N"), request);
                BinaryPrimitives.WriteDoubleLittleEndian(request.AsSpan(32), area.West);
                BinaryPrimitives.WriteDoubleLittleEndian(request.AsSpan(40), area.South);
                BinaryPrimitives.WriteDoubleLittleEndian(request.AsSpan(48), area.East);
                BinaryPrimitives.WriteDoubleLittleEndian(request.AsSpan(56), area.North);
                BinaryPrimitives.WriteInt32LittleEndian(request.AsSpan(64), featureLimit);
                queryBytes.CopyTo(request, 68);
                uint command = includeRoutingNodes ? 5u : includeRouteMembers ? 4u : 2u;
                var result = await ExchangeAsync(command, request, deadline.Token).ConfigureAwait(false);
                if (_process is { HasExited: false } process)
                {
                    process.Refresh();
                    if (process.WorkingSet64 > 768L * 1024 * 1024) Stop();
                }
                return result;
            }
            catch (QueryRejected)
            {
                throw;
            }
            catch (Exception error) when (error is IOException or OperationCanceledException or InvalidOperationException
                or JsonException or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
            {
                Stop();
                if (token.IsCancellationRequested) token.ThrowIfCancellationRequested();
                if (accepted && allowSpatialRetry && error is OperationCanceledException && deadline.IsCancellationRequested)
                    throw new GeoDeskQueryTimeoutException($"GeoDesk 局部查询超时：{source.DisplayName}。", error);
                if (accepted) _failures[key] = _failures.GetValueOrDefault(key) + 1;
                throw new IOException(accepted
                    ? $"查询子进程异常或超时：{source.DisplayName}。原有地图及项目仍可使用。"
                    : "无法启动 GeoDesk 查询子进程。", error);
            }
        }
        finally { _gate.Release(); }
    }

    private async Task EnsureProcessAsync(CancellationToken token)
    {
        if (_process is { HasExited: false }) return;
        Stop();
        if (!File.Exists(executable)) throw new IOException("程序缺少 GeoDesk 查询子进程。");
        var info = new ProcessStartInfo(Path.GetFullPath(executable))
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true
        };
        _process = Process.Start(info) ?? throw new IOException("GeoDesk 查询子进程未启动。");
        Starts++;
        await ExchangeAsync(0, [], token).ConfigureAwait(false);
    }

    private async Task CloseSourceAsync(Guid id, CancellationToken token)
    {
        await ExchangeAsync(3, Encoding.ASCII.GetBytes(id.ToString("N")), token).ConfigureAwait(false);
        _open.Remove(id);
        _order.Remove(id);
    }

    private async Task<GeoDeskQueryResult> ExchangeAsync(uint command, byte[] bytes, CancellationToken token)
    {
        var process = _process!;
        var input = process.StandardInput.BaseStream;
        var output = process.StandardOutput.BaseStream;
        var header = new byte[12];
        uint id = ++_requestId;
        BinaryPrimitives.WriteUInt32LittleEndian(header, id);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4), command);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(8), bytes.Length);
        await input.WriteAsync(header, token).ConfigureAwait(false);
        if (bytes.Length != 0) await input.WriteAsync(bytes, token).ConfigureAwait(false);
        await input.FlushAsync(token).ConfigureAwait(false);

        var features = new List<JsonElement>();
        // Reuse a small receive buffer per exchange. Large geometries must not
        // keep their scratch space alive for the rest of a dense tile.
        byte[] scratch = [];
        while (true)
        {
            await output.ReadExactlyAsync(header, token).ConfigureAwait(false);
            if (BinaryPrimitives.ReadUInt32LittleEndian(header) != id)
                throw new IOException("GeoDesk 响应编号不匹配。");
            uint status = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(4));
            int length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(8));
            if (length is < 0 or > 8 * 1024 * 1024) throw new IOException("GeoDesk 响应过大。");
            if (length > scratch.Length && length <= 65536)
                scratch = new byte[Math.Max(length, Math.Max(1024, scratch.Length * 2))];
            var payload = length <= scratch.Length ? scratch : new byte[length];
            await output.ReadExactlyAsync(payload.AsMemory(0, length), token).ConfigureAwait(false);
            switch (status)
            {
                case 0: return new(features, false);
                case 1:
                    // Parse owns the exact frame contents independently of scratch.
                    features.Add(JsonElement.Parse(payload.AsSpan(0, length)));
                    break;
                case 2: return new(features, true);
                case 3: throw new QueryRejected(Encoding.UTF8.GetString(payload, 0, length));
                default: throw new IOException("未知的 GeoDesk 响应。");
            }
        }
    }

    private void Stop()
    {
        _open.Clear();
        _order.Clear();
        var process = _process;
        _process = null;
        if (process is null) return;
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(2000);
            }
        }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
        finally { process.Dispose(); }
    }

    public async Task ReleaseIdleAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try { Stop(); }
        finally { _gate.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        _lifetime.Cancel();
        await _gate.WaitAsync().ConfigureAwait(false);
        try { _disposed = true; Stop(); }
        finally { _gate.Release(); }
    }

    private sealed class QueryRejected(string message) : IOException(message);
}
