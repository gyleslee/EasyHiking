using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using HikingGuide.Application.Maps;

namespace HikingGuide.Infrastructure.Maps.GeoDesk;

public sealed class GeoDeskTool(string executable)
{
    public const string ToolVersion = "2.5.3";
    public string Executable { get; } = Path.GetFullPath(executable);
    public bool IsAvailable => File.Exists(Executable);
    public static string DefaultPath => Path.Combine(AppContext.BaseDirectory, "GeoDesk", "gol.exe");

    public async Task<string> BuildAsync(string target, string source, IProgress<GeoDeskProgress>? progress, CancellationToken token)
    {
        var stage = "构建 GOL";
        progress?.Report(new(stage, Path.GetFileName(source)));
        return await RunAsync(["build", target, source], Path.GetDirectoryName(target)!, stage, null, progress, token);
    }

    public async Task<(VectorCoverage Bounds, long Count, string Log)> InspectAsync(string database, IProgress<GeoDeskProgress>? progress, CancellationToken token)
    {
        var directory = Path.GetDirectoryName(database)!;
        var log = await RunAsync(["check", database], directory, "校验 GOL", null, progress, token);
        if (!log.Contains("No errors found", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("GeoDesk 未确认数据库完整。 " + log.Trim());
        var bounds = new BoundsAccumulator();
        long count = 0;
        await RunAsync(["query", database, "nwr", "-f", "geojsonl", "-k", "id"], directory, "读取覆盖范围",
            line =>
            {
                if (string.IsNullOrWhiteSpace(line)) return;
                using var json = JsonDocument.Parse(line);
                if (json.RootElement.TryGetProperty("geometry", out var geometry)) bounds.IncludeGeometry(geometry);
                count++;
            }, progress, token);
        if (count == 0 || bounds.Result is not { } coverage)
            throw new InvalidDataException("GOL 中没有可查询的坐标或 OSM 对象。");
        return (coverage, count, log);
    }

    public async Task<IReadOnlyList<GeoDeskFeatureEvidence>> QueryExamplesAsync(string database, VectorCoverage? bounds, CancellationToken token)
    {
        var results = new List<GeoDeskFeatureEvidence>();
        foreach (var query in new[] { "w[highway]", "n[natural=peak]", "w[waterway]" })
        {
            var arguments = new List<string> { "query", database, query, "-f", "geojsonl", "-k", "name,highway,natural,waterway,ele" };
            if (bounds is not null)
                arguments.AddRange(["-b", FormattableString.Invariant($"{bounds.West},{bounds.South},{bounds.East},{bounds.North}")]);
            long count = 0;
            string? first = null;
            await RunAsync(arguments, Path.GetDirectoryName(database)!, "查询 OSM 对象",
                line =>
                {
                    if (string.IsNullOrWhiteSpace(line)) return;
                    count++;
                    if (first is null)
                    {
                        using var json = JsonDocument.Parse(line);
                        var root = json.RootElement;
                        var position = new BoundsAccumulator();
                        position.IncludeGeometry(root.GetProperty("geometry"));
                        first = $"{root.GetProperty("id").GetString()} · {position.Result} · {root.GetProperty("properties").GetRawText()}";
                    }
                }, null, token);
            results.Add(new(query, count, first));
        }
        return results;
    }

    private async Task<string> RunAsync(IEnumerable<string> args, string directory, string stage,
        Action<string>? onData, IProgress<GeoDeskProgress>? progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!IsAvailable) throw new FileNotFoundException("未找到随软件部署的 GeoDesk GOL 工具。", Executable);
        // gol.exe writes human-readable console messages in the Windows ANSI code page.
        // Its machine-readable query stream is UTF-8, independent of that code page.
        var consoleEncoding = OperatingSystem.IsWindows()
            ? CodePagesEncodingProvider.Instance.GetEncoding(0) ?? Encoding.UTF8
            : Encoding.UTF8;
        var start = new ProcessStartInfo(Executable) { WorkingDirectory = directory, UseShellExecute = false,
            CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = onData is null ? consoleEncoding : Encoding.UTF8,
            StandardErrorEncoding = consoleEncoding };
        start.Environment["TMP"] = directory;
        start.Environment["TEMP"] = directory;
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new IOException("无法启动 GeoDesk。");
        process.StandardInput.Close();
        using var cancellation = token.Register(() => Terminate(process));
        async Task<string> DrainAsync(StreamReader reader, Action<string>? action)
        {
            var tail = new StringBuilder();
            try
            {
                while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
                {
                    if (action is not null) action(line);
                    else
                    {
                        tail.AppendLine(line);
                        if (tail.Length > 32000) tail.Remove(0, tail.Length - 32000);
                        if (!string.IsNullOrWhiteSpace(line)) progress?.Report(new(stage, line.Trim()));
                    }
                }
            }
            catch { Terminate(process); throw; }
            return tail.ToString();
        }
        var stdout = DrainAsync(process.StandardOutput, onData);
        var stderr = DrainAsync(process.StandardError, null);
        await Task.WhenAll(stdout, stderr, process.WaitForExitAsync()).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        var log = stdout.Result + stderr.Result;
        if (process.ExitCode != 0) throw new IOException($"{stage}失败（GeoDesk 返回 {process.ExitCode}）。{Environment.NewLine}{log.Trim()}");
        return log;
    }

    private static void Terminate(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
    }

    private sealed class BoundsAccumulator
    {
        private double _west = double.PositiveInfinity, _south = double.PositiveInfinity;
        private double _east = double.NegativeInfinity, _north = double.NegativeInfinity;
        public VectorCoverage? Result => double.IsFinite(_west) ? new(_west, _south, _east, _north) : null;

        public void IncludeGeometry(JsonElement geometry)
        {
            if (geometry.ValueKind != JsonValueKind.Object) return;
            if (geometry.TryGetProperty("coordinates", out var coordinates)) IncludeCoordinates(coordinates);
            if (geometry.TryGetProperty("geometries", out var children))
                foreach (var child in children.EnumerateArray()) IncludeGeometry(child);
        }

        private void IncludeCoordinates(JsonElement coordinates)
        {
            if (coordinates.ValueKind != JsonValueKind.Array || coordinates.GetArrayLength() == 0) return;
            if (coordinates[0].ValueKind == JsonValueKind.Array)
            {
                foreach (var part in coordinates.EnumerateArray()) IncludeCoordinates(part);
                return;
            }
            if (coordinates.GetArrayLength() < 2 || !coordinates[0].TryGetDouble(out var x) ||
                !coordinates[1].TryGetDouble(out var y) || !double.IsFinite(x) || !double.IsFinite(y)) return;
            _west = Math.Min(_west, x); _east = Math.Max(_east, x);
            _south = Math.Min(_south, y); _north = Math.Max(_north, y);
        }
    }
}
