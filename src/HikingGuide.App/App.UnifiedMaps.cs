using System.IO;
using System.Text.Json;
using System.Windows;
using HikingGuide.Application.Maps;
using HikingGuide.Core.Models;
using HikingGuide.Infrastructure.Maps.OfflineTiles;
using HikingGuide.Infrastructure.Maps.Themes;
using HikingGuide.Infrastructure.Projects;

namespace HikingGuide.App;

public partial class App
{
    internal UnifiedMaps MapRegistry { get; } = new(new ApplicationDataPaths().RootDirectory);
    internal UnifiedMaps.Inventory? MapInventory { get; private set; }

    internal async Task RefreshMapRegistryAsync(IGlobalSettingsService settings, bool notify = true)
    {
        try
        {
            var inventory = MapRegistry.Read();
            if ((inventory.Files.Count != 0 || inventory.Legacy.Length != 0) &&
                !Directory.Exists(Path.Combine(new ApplicationDataPaths().RootDirectory, "g7-pre-migration")))
                MapRegistry.BackupBeforeMigration();
            bool changed = UnifiedMaps.Sync(settings.Current, inventory);
            MapInventory = inventory;
            if (notify) settings.NotifyMapSettingsChanged();
            if (changed) await settings.SaveAsync();
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            _loggingService?.Error(error, "无法同步统一离线地图库");
        }
    }

    internal async Task RenameMountedMapAsync(IGlobalSettingsService settings, Guid id, string name)
    {
        var state = MapRegistry.Read().State;
        state.Names[id] = name;
        MapRegistry.Save(state);
        await RefreshMapRegistryAsync(settings);
    }

    internal string MountedMapName(Guid id, string original) =>
        MapInventory?.State.Names.GetValueOrDefault(id,original) ?? original;

    internal string[] AffectedMapCombinations(IEnumerable<Guid> ids)
    {
        var selected = ids.ToHashSet();
        var data = MapRegistry.Read();
        return data.State.Combinations.Where(item => item.Members.Any(member => selected.Contains(member.FileId)))
            .Select(item => item.Name).Concat(data.Legacy.Where(item => item.FileIds.Any(selected.Contains)).Select(item => item.Name))
            .Distinct().ToArray();
    }

    internal object? UnifiedMemberPayload(UnifiedMapMember member, UnifiedMapFile file,
        IReadOnlyDictionary<Guid,string> gol, IReadOnlyDictionary<Guid,string> maps,
        IReadOnlyDictionary<Guid,MountedLayer[]> mounted, CompiledTheme? combinationTheme)
    {
        var theme = file.Vector ? ResolveMemberTheme(member, combinationTheme) : null;
        string[] native = ["roads","waterways","water","landcover","landuse","buildings","places","city_admin_labels","pois","boundaries","routes","map_lines","contours"];
        if (mounted.TryGetValue(file.Id,out var layers) && layers.FirstOrDefault() is {} layer)
        {
            var info = layer.Source.Info;
            return new { source=file.Id, memberKey=member.Id, layer.Revision,info.IsVector,info.TileSize,info.MinZoom,info.MaxZoom,
                info.Bounds,info.Layers, opacity=member.Opacity,aboveContours=false,
                url=$"https://hikingguide-mounted.local/{file.Id:N}/{layer.Revision}/{{z}}/{{x}}/{{y}}.tile",
                schema=layer.Schema,fields=layer.Fields,theme, member.Categories,role=member.Role.ToString() };
        }
        var tiles = file.Format == UnifiedMapFormat.Gol ? gol : maps;
        if (!tiles.TryGetValue(file.Id,out var revision)) return null;
        var host = file.Format == UnifiedMapFormat.Gol ? "geodesk" : "mapsforge";
        var vectorLayers = native.Select(name => new { name,fields=new[]{"name"},geometryMask=name switch
        {
            "roads" or "waterways" or "routes" or "boundaries" or "map_lines" or "contours" => 4,
            "pois" or "places" or "city_admin_labels" => 2,
            _ => 8
        } });
        return new { source=file.Id,memberKey=member.Id,revision,isVector=true,tileSize=512,file.MinZoom,file.MaxZoom,
            layers=vectorLayers,opacity=member.Opacity,aboveContours=false,theme,member.Categories,role=member.Role.ToString(),
            url=$"https://hikingguide-{host}.local/{file.Id:N}/{revision}/{{z}}/{{x}}/{{y}}.mvt" };
    }

    private CompiledTheme? ResolveMemberTheme(UnifiedMapMember member, CompiledTheme? combinationTheme)
    {
        if (member.ThemeId is null) return combinationTheme ?? ResolveVectorTheme(member.FileId);
        try
        {
            return VectorThemes.CompileOverride(member.Id, member.ThemeId, member.Mode) ??
                combinationTheme ?? ResolveVectorTheme(member.FileId);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or System.Xml.XmlException)
        {
            _loggingService?.Error(error, "组合成员主题不可用");
            return combinationTheme ?? ResolveVectorTheme(member.FileId);
        }
    }
}
