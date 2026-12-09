using System.IO;
using System.IO.Compression;
using System.Text.Json;
using System.Windows.Controls;
using System.Xml.Linq;
using HikingGuide.App.ViewModels;
using HikingGuide.Application.TrackFiles;
using HikingGuide.Core.Models;
using HikingGuide.Infrastructure.Maps.GeoDesk;
using HikingGuide.Infrastructure.Projects;
using HikingGuide.Infrastructure.TrackFiles;

namespace HikingGuide.App;

public partial class App
{
    private async Task<bool> RunTrackPoiExportSmokeAsync(MainWindow window, MainViewModel main, string output)
    {
        var checks = new Dictionary<string, bool>();
        var counts = new Dictionary<string, int>();
        string? error = null;
        try
        {
            var gpx = Environment.GetEnvironmentVariable("HIKINGGUIDE_SPATIAL_TEST_GPX")!;
            var track = (await new GpxTrackImporter().ImportAsync(gpx)).Tracks.First();
            var project = new HikingProject { Name = "沿途地物验收" };
            project.AddTrack(track);
            project.Waypoints.Add(new Waypoint { Name = "原有项目标注", AssociatedTrackId = track.Id,
                Latitude = track.StartPoint!.Latitude, Longitude = track.StartPoint.Longitude });
            var catalog = new PbfMapCatalog(Path.Combine(new ApplicationDataPaths().RootDirectory, "pbf-map-catalog.json"),
                new GeoDeskTool(GeoDeskTool.DefaultPath));
            var sources = catalog.Read().Sources.Where(source => File.Exists(source.DatabasePath)).ToArray();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            string folder = Path.GetDirectoryName(output)!;

            var dialog = new MergedExportWindow(project, sources.Length > 0) { Owner = window };
            dialog.Show();
            try
            {
                var panel = (TrackPoiExportPanel)((ContentControl)dialog.FindName("TrackPoiOptionsHost")).Content;
                checks["默认只导出轨迹与原有标注"] = panel.TryRead(true, out var original) && original is null;
                ((CheckBox)panel.Children[0]).IsChecked = true;
                checks["距离与类别设置可用"] = panel.TryRead(true, out var options) && options is { Radius: 200, Categories.Length: > 0 };
                await CaptureT10ElementAsync(panel, System.Windows.Media.Brushes.White,
                    Path.Combine(folder, "轨迹导出沿途地物.png"), cropParentOffset: true);

                foreach (var format in new[] { TrackFileFormat.Gpx, TrackFileFormat.Kml, TrackFileFormat.Kmz })
                {
                    string extension = format.ToString().ToLowerInvariant();
                    string path = Path.Combine(folder, $"轨迹及沿途地物.{extension}");
                    await main.WriteSelectedTrackExportAsync(project, track, null, format, path, sources, options,
                        new Progress<TrackOperationProgress>(), timeout.Token);
                    XDocument xml;
                    if (format == TrackFileFormat.Kmz)
                    {
                        using var archive = ZipFile.OpenRead(path);
                        using var doc = archive.GetEntry("doc.kml")!.Open();
                        xml = XDocument.Load(doc);
                    }
                    else xml = XDocument.Load(path);
                    var markers = format == TrackFileFormat.Gpx
                        ? xml.Descendants().Where(node => node.Name.LocalName == "wpt")
                        : xml.Descendants().Where(node => node.Name.LocalName == "Placemark" &&
                            node.Elements().Any(child => child.Name.LocalName == "Point"));
                    var exportedPois = markers.Where(node => node.Elements().Any(child =>
                        child.Name.LocalName is "description" or "desc" && child.Value.Contains("距轨迹："))).ToArray();
                    counts[extension] = exportedPois.Length;
                    checks[$"{extension} 地物标注省略来源和 OSM ID"] = exportedPois.Length > 0 &&
                        exportedPois.All(node => node.Descendants().All(child => child.Name.LocalName != "src" &&
                            !child.Value.Contains("来源：") && !child.Value.Contains("OpenStreetMap") && !child.Value.Contains("OSM ID")));
                    checks[$"{extension} 保留轨迹、原有标注和 GOL 地物"] = counts[extension] > 0 &&
                        markers.Any(node => node.Elements().Any(child => child.Name.LocalName == "name" && child.Value == "原有项目标注")) &&
                        xml.Descendants().Any(node => node.Name.LocalName == (format == TrackFileFormat.Gpx ? "trkseg" : "LineString"));
                }
                checks["三种格式的地物数量一致"] = counts.Values.Distinct().Count() == 1;
                string plain = Path.Combine(folder, "只导出原有标注.gpx");
                await main.WriteSelectedTrackExportAsync(project, track, null, TrackFileFormat.Gpx, plain, sources, null,
                    new Progress<TrackOperationProgress>(), timeout.Token);
                checks["未勾选时文件和项目没有新增标注"] = project.Waypoints.Count == 1 &&
                    XDocument.Load(plain).Descendants().Count(node => node.Name.LocalName == "wpt") == 1;
            }
            finally { dialog.Close(); }
        }
        catch (Exception exception) { error = exception.ToString(); }
        bool passed = error is null && checks.Count == 10 && checks.Values.All(ok => ok);
        await File.WriteAllTextAsync(output, JsonSerializer.Serialize(new { passed, checks, counts, error },
            new JsonSerializerOptions { WriteIndented = true }));
        return passed;
    }
}
