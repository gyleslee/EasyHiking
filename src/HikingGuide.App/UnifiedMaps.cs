using System.IO;
using System.Text.Json;
using HikingGuide.Core.Models;
using HikingGuide.Application.Maps;
using System.Text.Json.Serialization;
using HikingGuide.Infrastructure.Maps.GeoDesk;
using HikingGuide.Infrastructure.Maps.Mapsforge;
using HikingGuide.Infrastructure.Maps.OfflineTiles;
using HikingGuide.Infrastructure.Projects;

namespace HikingGuide.App;

internal enum UnifiedMapFormat { Gol, Map, PmTiles, MbTiles, Xyz, Online }
internal enum UnifiedMapRole { BaseMap, Supplement, Overlay }
internal sealed record UnifiedMapFile(Guid Id, string Name, string Path, UnifiedMapFormat Format, bool Available,
    bool Vector, int MinZoom, int MaxZoom, string? Attribution = null)
{
    public string Display => (Format == UnifiedMapFormat.Online ? $"{Name}  ·  在线" : $"{Name}  ·  {Format}  ·  {Path}") +
        (Available ? "" : "  ·  不可用");
}
internal sealed record UnifiedMapMember(Guid Id, Guid FileId, bool Enabled = true, double Opacity = 1,
    UnifiedMapRole Role = UnifiedMapRole.BaseMap, string? ThemeId = null, string? Mode = null, string[]? Categories = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Online = false);
internal sealed record UnifiedMapCombination(Guid Id, string Name, UnifiedMapMember[] Members);
internal sealed record LegacyMapCombination(Guid Id, string Name, UnifiedMapFormat Format, bool Available, UnifiedMapMember[] Members)
{
    public Guid[] FileIds => Members.Select(member=>member.FileId).ToArray();
    public string Display => $"{Name}  ·  旧版 {Format}  ·  {FileIds.Length} 个成员" + (Available ? "" : "  ·  不可用");
}

internal sealed class UnifiedMaps(string root)
{
    private const int Schema = 1;
    private readonly string path = System.IO.Path.Combine(root, "unified-maps.json");
    private readonly PbfMapCatalog gol = new(System.IO.Path.Combine(root, "pbf-map-catalog.json"), new GeoDeskTool(GeoDeskTool.DefaultPath));
    private readonly MapsforgeCatalog map = new(root);
    private readonly MountedTileCatalog offline = new(root);
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public sealed record State(int Version, Dictionary<Guid, string> Names, UnifiedMapCombination[] Combinations);
    public sealed record Inventory(State State, Dictionary<Guid, UnifiedMapFile> Files, LegacyMapCombination[] Legacy);

    public Inventory Read()
    {
        var state = File.Exists(path)
            ? JsonSerializer.Deserialize<State>(File.ReadAllText(path), Json) ?? throw new InvalidDataException("统一地图库为空。")
            : new State(Schema, [], []);
        if (state.Version != Schema) throw new InvalidDataException("此版本不能读取当前统一地图库。");
        var g = gol.Read();
        var m = map.Read();
        var t = offline.Read();
        string Name(Guid id, string original) => state.Names.GetValueOrDefault(id, original);
        static UnifiedMapFormat TileFormat(MountedTileSource item) => item.Info.Format switch
        {
            "PMTiles v3" => UnifiedMapFormat.PmTiles,
            "MBTiles" => UnifiedMapFormat.MbTiles,
            _ => UnifiedMapFormat.Xyz
        };
        var files = g.Sources.Select(item => new UnifiedMapFile(item.Id, Name(item.Id,item.DisplayName),
                item.DatabasePath ?? item.SourcePath ?? "", UnifiedMapFormat.Gol,
                (item.LastVerifiedTime.HasValue || item.BuildStatus == "已验证") && File.Exists(item.DatabasePath), true, 0, 14, "© OpenStreetMap contributors"))
            .Concat(m.Files.Select(item => new UnifiedMapFile(item.Id,Name(item.Id,item.Name),item.Path,UnifiedMapFormat.Map,
                item.Status == "文件头已验证",true,0,21,"© OpenStreetMap contributors")))
            .Concat(t.Sources.Select(item => new UnifiedMapFile(item.Id,Name(item.Id,item.Name),item.Path,TileFormat(item),
                TileCurrent(item),item.Info.IsVector,item.Info.MinZoom,item.Info.MaxZoom,item.Info.Attribution)))
            .ToDictionary(file => file.Id);
        bool Any(IEnumerable<Guid> ids) => ids.Any(id => files.GetValueOrDefault(id)?.Available == true);
        var legacy = g.Configurations.Select(item => new LegacyMapCombination(item.Id,item.Name,UnifiedMapFormat.Gol,
                Any(item.Members.Where(member => member.Enabled).Select(member => member.SourceId)),
                item.Members.OrderBy(member=>member.Priority).Select(member=>new UnifiedMapMember(member.SourceId,member.SourceId,member.Enabled)).ToArray()))
            .Concat(m.Combinations.Select(item => new LegacyMapCombination(item.Id,item.Name,UnifiedMapFormat.Map,
                Any(item.Members.Where(member => member.Enabled).Select(member => member.FileId)),
                item.Members.OrderByDescending(member=>member.Priority).Select(member=>new UnifiedMapMember(member.FileId,member.FileId,member.Enabled,
                    Role:(UnifiedMapRole)member.Purpose,Categories:member.Categories.Length>0?member.Categories:item.CategoryFilter)).ToArray())))
            .Concat(t.Collections.Select(item => new LegacyMapCombination(item.Id,item.Name,UnifiedMapFormat.PmTiles,
                Any(item.Members.Where(member => member.Enabled).Select(member => member.SourceId)),
                item.Members.OrderByDescending(member=>member.Priority).Select(member=>new UnifiedMapMember(member.SourceId,member.SourceId,
                    member.Enabled,member.Opacity,member.Purpose=="专题叠加"?UnifiedMapRole.Overlay:
                        member.Purpose=="区域补充"?UnifiedMapRole.Supplement:UnifiedMapRole.BaseMap)).ToArray())))
            .ToArray();
        return new(state, files, legacy);
    }

    private static bool TileCurrent(MountedTileSource item)
    {
        if (!item.Enabled) return false;
        if (item.Info.Format == "XYZ 目录") return Directory.Exists(item.Path);
        var file = new FileInfo(item.Path);
        return file.Exists && file.Length == item.Bytes && file.LastWriteTimeUtc == item.Modified;
    }

    public void BackupBeforeMigration()
    {
        var destination = System.IO.Path.Combine(root, "g7-pre-migration");
        if (Directory.Exists(destination)) return;
        var staging = destination + "-" + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(staging);
        foreach (var name in new[] { "settings.json", "pbf-map-catalog.json", "mapsforge-catalog.json", "offline-mounts.json" })
        {
            var source = System.IO.Path.Combine(root,name);
            if (File.Exists(source)) File.Copy(source,System.IO.Path.Combine(staging,name));
        }
        Directory.Move(staging,destination);
    }

    public void Save(State state)
    {
        Directory.CreateDirectory(root);
        var staging = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(staging, JsonSerializer.Serialize(state, Json));
            File.Move(staging, path, true);
        }
        finally { File.Delete(staging); }
    }

    public static Dictionary<Guid, MapSourceDefinition> OnlineSources(GlobalSettings settings) =>
        settings.MapSources.Where(source => !source.IsLocalCollection && source.Enabled &&
            MapLayerStackService.IsAvailable(source, source.EffectiveUsage)).ToDictionary(source => source.Id);

    public static bool Sync(GlobalSettings settings, Inventory inventory)
    {
        bool changed = false;
        var sources = settings.MapSources;
        var combinations = inventory.State.Combinations.ToDictionary(item => item.Id);
        var online = OnlineSources(settings);
        bool MemberAvailable(UnifiedMapMember member) => member.Online ? online.ContainsKey(member.FileId) :
            inventory.Files.GetValueOrDefault(member.FileId)?.Available == true;
        // Existing registrations keep their source IDs, names and usage settings.
        var legacy = inventory.Legacy.ToDictionary(item => item.Id);
        foreach (var source in sources.Where(source => source.IsLocalCollection))
        {
            if (source.UnifiedCombinationId is Guid combination)
                source.LocalAvailable = combinations.TryGetValue(combination,out var configured) && configured.Members.Any(member =>
                    member.Enabled && MemberAvailable(member));
            else if ((source.GeoDeskConfigurationId ?? source.MapsforgeConfigurationId ?? source.OfflineCollectionId) is Guid id)
            {
                var legacyCombination = legacy.GetValueOrDefault(id);
                source.IsLegacyMapCombination = !source.ManagedMountedFile && legacyCombination is not null;
                source.LocalAvailable = legacyCombination?.Available ?? inventory.Files.GetValueOrDefault(id)?.Available == true;
            }
        }
        foreach (var file in inventory.Files.Values)
        {
            var source = sources.FirstOrDefault(item => item.ManagedMountedFile && item.Id == file.Id);
            // A never-built PBF does not enter the map selector.
            if (source is null && !file.Available) continue;
            if (source is null)
            {
                source = new() { Id = file.Id, ManagedMountedFile = true, Usage = MapSourceUsage.Both };
                sources.Add(source);
                changed = true;
            }
            if (source.Name != file.Name || source.MinZoom != file.MinZoom || source.MaxZoom != file.MaxZoom ||
                source.Attribution != file.Attribution || source.OfflineHasVector != (file.Vector && file.Format is not (UnifiedMapFormat.Gol or UnifiedMapFormat.Map)))
            {
                var index=sources.IndexOf(source);
                source=source.DeepCopy();
                sources[index]=source;
                changed=true;
            }
            source.Name = file.Name;
            source.MinZoom = file.MinZoom;
            source.MaxZoom = file.MaxZoom;
            source.Attribution = file.Attribution;
            source.LocalAvailable = file.Available;
            source.GeoDeskConfigurationId = file.Format == UnifiedMapFormat.Gol ? file.Id : null;
            source.MapsforgeConfigurationId = file.Format == UnifiedMapFormat.Map ? file.Id : null;
            source.OfflineCollectionId = file.Format is UnifiedMapFormat.Gol or UnifiedMapFormat.Map ? null : file.Id;
            source.OfflineHasVector = source.OfflineCollectionId.HasValue && file.Vector;
        }
        foreach (var old in inventory.Legacy.Where(item => item.Available &&
            (item.Format is UnifiedMapFormat.Gol or UnifiedMapFormat.Map || item.FileIds.Length > 1)))
        {
            if(sources.Any(source => !source.ManagedMountedFile &&
                (source.GeoDeskConfigurationId ?? source.MapsforgeConfigurationId ?? source.OfflineCollectionId) == old.Id))continue;
            sources.Add(new() { Id=old.Id, Name=old.Name, Usage=MapSourceUsage.Both, IsLegacyMapCombination=true,
                GeoDeskConfigurationId=old.Format==UnifiedMapFormat.Gol?old.Id:null,
                MapsforgeConfigurationId=old.Format==UnifiedMapFormat.Map?old.Id:null,
                OfflineCollectionId=old.Format==UnifiedMapFormat.PmTiles?old.Id:null,
                OfflineHasVector=old.Format==UnifiedMapFormat.PmTiles&&old.FileIds.Any(id=>inventory.Files.GetValueOrDefault(id)?.Vector==true),
                MaxZoom=old.Format==UnifiedMapFormat.Gol?14:21 });
            changed=true;
        }
        foreach (var config in combinations.Values)
        {
            var source = sources.FirstOrDefault(item => item.UnifiedCombinationId == config.Id);
            if (source is null)
            {
                source = new() { Id = config.Id, UnifiedCombinationId = config.Id, Usage = MapSourceUsage.Both, MaxZoom = 22 };
                sources.Add(source);
                changed = true;
            }
            var active = config.Members.Where(member => member.Enabled).ToArray();
            var attribution = string.Join(" | ", active.Select(member => member.Online
                    ? online.GetValueOrDefault(member.FileId)?.Attribution
                    : inventory.Files.GetValueOrDefault(member.FileId)?.Attribution)
                .Where(value => !string.IsNullOrEmpty(value)).Distinct());
            if (source.Name != config.Name || source.Attribution != attribution)
            {
                var index=sources.IndexOf(source);
                source=source.DeepCopy();
                sources[index]=source;
                changed=true;
            }
            source.Name = config.Name;
            source.Attribution = attribution;
            source.LocalAvailable = active.Any(MemberAvailable);
        }
        changed |= sources.RemoveAll(source => source.UnifiedCombinationId is Guid id && !combinations.ContainsKey(id)) > 0;
        return changed;
    }
}
