using System.IO;
using System.Windows;
using System.Windows.Controls;
using HikingGuide.Application.Maps;
using HikingGuide.Application.TrackFiles;
using HikingGuide.Core.Models;
using HikingGuide.Infrastructure.Maps.GeoDesk;
using HikingGuide.Infrastructure.Projects;
using HikingGuide.Infrastructure.TrackFiles;

namespace HikingGuide.App.ViewModels;

public sealed partial class MainViewModel
{
    internal async Task WriteSelectedTrackExportAsync(HikingProject project, Track track, SplitSection? section,
        TrackFileFormat format, string path, PbfMapSource[] sources, TrackPoiExportOptions? options,
        IProgress<TrackOperationProgress> progress, CancellationToken token)
    {
        var poi = options is null ? null : await ReadTrackExportPoiAsync(options, sources,
            [ProjectMergedExportService.TrackInScope(track, section)], progress, token);
        if (format is TrackFileFormat.Kml or TrackFileFormat.Kmz)
            await new ProjectMergedExportService().ExportTrackAsync(project, track, section, format, path, true, token, poi?.Waypoints);
        else
            await Task.Run(() => _trackFiles.ExportAsync(format, new TrackExportRequest
            {
                DocumentName = track.Name ?? project.Name,
                Tracks = [track],
                Waypoints = project.Waypoints.Where(waypoint => waypoint.AssociatedTrackId == track.Id)
                    .Concat(poi?.Waypoints ?? []).ToArray()
            }, path, true, progress, token), token);
        ReportTrackExport($"导出完成：{Path.GetFileName(path)}", poi);
    }
    internal PbfMapSource[] GetTrackExportGolSources()
    {
        try
        {
            var catalog = new PbfMapCatalog(Path.Combine(new ApplicationDataPaths().RootDirectory, "pbf-map-catalog.json"),
                new GeoDeskTool(GeoDeskTool.DefaultPath));
            return catalog.Read().Sources.Where(source => File.Exists(source.DatabasePath)).ToArray();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            _log.Error(error, "无法读取沿途地物导出的 GOL 目录。");
            return [];
        }
    }

    private static bool CanSearchExportTracks(IEnumerable<Track> tracks) =>
        tracks.Any(track => track.Segments.Any(segment => segment.Points.Count >= 2));

    private static bool ChooseTrackPoiOptions(TrackFileFormat format, string name, bool available, out TrackPoiExportOptions? options)
    {
        options = null;
        if (!available) return true;
        var panel = new TrackPoiExportPanel();
        if(format==TrackFileFormat.Unknown)panel.DirectSearch();
        var content = new StackPanel { Margin = new(16) };
        var dialog = new Window
        {
            Title = format==TrackFileFormat.Unknown?"搜索沿途地物作为标注点":$"导出 {format.ToString().ToUpperInvariant()}", Owner = System.Windows.Application.Current.MainWindow,
            Width = 440, SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false, Content = content
        };
        content.Children.Add(new TextBlock { Text = name, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap,
            Margin = new(0, 0, 0, 10) });
        content.Children.Add(panel);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new(0, 10, 0, 0) };
        var next = new Button { Content = "确定", IsDefault = true, Padding = new(10, 4, 10, 4), Margin = new(0, 0, 8, 0) };
        actions.Children.Add(next);
        actions.Children.Add(new Button { Content = "取消", IsCancel = true, Padding = new(10, 4, 10, 4) });
        content.Children.Add(actions);
        TrackPoiExportOptions? selected = null;
        next.Click += (_, _) =>
        {
            if (panel.TryRead(true, out selected)) dialog.DialogResult = true;
        };
        bool confirmed = dialog.ShowDialog() == true;
        options = selected;
        return confirmed;
    }

    internal async Task<HikingRouteWaypoints?> ReadTrackExportPoiAsync(TrackPoiExportOptions? options, PbfMapSource[] sources,
        Track[] tracks, IProgress<TrackOperationProgress> progress, CancellationToken token)
    {
        if (options is null) return null;
        progress.Report(new("正在搜索 GOL 沿途地物……"));
        var result = await Task.Run(() => HikingRouteExport.FindAlongTrackWaypointsAsync(GeoDeskQueryWorker.DefaultExecutable,
            sources, tracks, options.Radius, options.Categories, options.IncludeUnnamed, token), token);
        progress.Report(new($"正在写入轨迹和 {result.Waypoints.Length} 个沿途地物……"));
        return result;
    }

    private void ReportTrackExport(string message, HikingRouteWaypoints? poi)
    {
        StatusText = poi is null ? message : $"{message} · 沿途地物 {poi.Waypoints.Length} 个";
        if (poi is { Notes.Length: > 0 })
            _dialogs.ShowWarning("沿途地物导出提示", StatusText + "\n" + string.Join("\n", poi.Notes));
    }
}
