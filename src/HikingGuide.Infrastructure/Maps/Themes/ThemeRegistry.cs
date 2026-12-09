using System.Text.Json;

namespace HikingGuide.Infrastructure.Maps.Themes;

public sealed record ThemeBinding(string ThemeId, string Mode, Dictionary<string, bool> Options);
public sealed record ThemeRegistration(string Hash, string Name);
public sealed class ThemeRegistry
{
    private readonly string _root;
    private readonly string _metadata;
    private readonly string _personalRoot;
    private readonly Dictionary<string, ThemePackage> _packages = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ThemePackage> _retainedPackages = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, (ThemeBinding Binding, CompiledTheme Compiled)> _compiled = [];
    private readonly Dictionary<(string Hash, string Id), ThemeAsset> _assets = [];
    private readonly Dictionary<string, (PersonalThemeState State, MapsforgeTheme Theme)> _personal = [];
    private State _state = new();
    public string? ReadError { get; private set; }
    public static bool IsBuiltIn(string id) => id == BuiltInMapTheme.Id;
    public IEnumerable<MapsforgeTheme> Themes => new[] { BuiltInMapTheme.Theme }.Concat(_packages.Values.SelectMany(p => p.Themes))
        .Concat(_personal.Values.Select(p=>p.Theme));
    public ThemeRegistry(string dataDirectory)
    {
        _root = Path.Combine(dataDirectory, "VectorThemes");
        _metadata = Path.Combine(_root, "registry.json");
        _personalRoot = Path.Combine(_root, "UserThemes");
        Reload();
    }

    public void Reload()
    {
        _packages.Clear();
        _retainedPackages.Clear();
        _compiled.Clear();
        _assets.Clear();
        _personal.Clear();
        ReadError = null;
        try
        {
            _state = File.Exists(_metadata) ? JsonSerializer.Deserialize<State>(File.ReadAllText(_metadata)) ?? new() : new();
            foreach (var entry in _state.Packages)
            {
                try
                {
                    if (!Hex(entry.Hash)) continue;
                    var package = new ThemePackage(PackagePath(entry.Hash), entry.Name);
                    if (package.Hash == entry.Hash) _packages[entry.Hash] = package;
                }
                catch (Exception error) when (error is IOException or InvalidDataException or System.Xml.XmlException or UnauthorizedAccessException)
                { ReadError = entry.Name + " · " + error.Message; }
            }
            if (Directory.Exists(_personalRoot))
                foreach (var file in Directory.EnumerateFiles(_personalRoot,"*.theme.json"))
                {
                    try
                    {
                        if (new FileInfo(file).Length > 64L*1024*1024) continue;
                        var state = JsonSerializer.Deserialize<PersonalThemeState>(File.ReadAllText(file));
                        if (state is null || !Guid.TryParseExact(state.Id,"N",out _) ||
                            !string.Equals(file,PersonalPath(state.Id),StringComparison.OrdinalIgnoreCase)) continue;
                        var document = new ThemeEditDocument(state);
                        var theme = document.Parse();
                        _personal[state.Id]=(state,theme);
                    }
                    catch (Exception error) when (error is IOException or InvalidDataException or JsonException or
                        System.Xml.XmlException or UnauthorizedAccessException or ArgumentException)
                    { ReadError=Path.GetFileName(file)+" · "+error.Message; }
                }
        }
        catch (Exception error) when (error is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
        { ReadError = error.Message; }
    }

    public IReadOnlyList<MapsforgeTheme> Import(string file, string? displayName = null)
    {
        var name = displayName ?? Path.GetFileNameWithoutExtension(file);
        name = name switch { "Locus-V5-outdoor" => "阿录主题", "Elevate5.7_260916" => "花间主题", _ => name };
        var package = new ThemePackage(file, name);
        Directory.CreateDirectory(_root);
        string temporary = Path.Combine(_root, Guid.NewGuid().ToString("N") + ".zip");
        try
        {
            if (Path.GetExtension(file).Equals(".xml", StringComparison.OrdinalIgnoreCase))
                package.SaveStandaloneZip(temporary);
            else File.Copy(file, temporary);
            package = new ThemePackage(temporary, name);
            if (_packages.TryGetValue(package.Hash, out var installed)) return installed.Themes;
            File.Move(temporary, PackagePath(package.Hash), overwrite: true);
            var next = _state with { Packages = [.. _state.Packages.Where(p => p.Hash != package.Hash), new(package.Hash, name)] };
            Write(next);
            _packages[package.Hash] = package;
            _retainedPackages.Remove(package.Hash);
            return package.Themes;
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    public ThemeBinding? GetBinding(Guid config) =>
        GetExplicitBinding(config) ?? new(BuiltInMapTheme.Id, BuiltInMapTheme.Theme.DefaultMode, []);

    public ThemeBinding? GetExplicitBinding(Guid config) =>
        _state.Bindings.TryGetValue(config, out var binding) && Themes.Any(t => t.Id == binding.ThemeId) ? binding : null;

    public IReadOnlyDictionary<string, bool>? GetCategoryPreferences(string themeId, string mode) =>
        _state.CategoryPreferences.GetValueOrDefault(themeId)?.GetValueOrDefault(mode);

    public void SetBinding(Guid config, ThemeBinding binding) => SetBinding(config, binding, false);

    public void SetBinding(Guid config, ThemeBinding binding, bool rememberCategories)
    {
        if (!Themes.Any(t => t.Id == binding.ThemeId)) throw new InvalidDataException("主题未安装。");
        var bindings = new Dictionary<Guid, ThemeBinding>(_state.Bindings) { [config] = binding };
        var next = _state with { Bindings = bindings };
        if (rememberCategories)
        {
            var preferences = new Dictionary<string, Dictionary<string, Dictionary<string, bool>>>(_state.CategoryPreferences);
            var modes = new Dictionary<string, Dictionary<string, bool>>(preferences.GetValueOrDefault(binding.ThemeId) ?? []);
            modes[binding.Mode] = new(binding.Options);
            preferences[binding.ThemeId] = modes;
            next = next with { CategoryPreferences = preferences };
        }
        Write(next);
        _compiled.Remove(config);
    }

    public void Remove(string themeId)
    {
        if (IsBuiltIn(themeId)) throw new InvalidOperationException("默认主题不可移除。");
        if (IsPersonal(themeId)) { RemovePersonal(themeId, BuiltInMapTheme.Id); return; }
        var theme = Themes.FirstOrDefault(t => t.Id == themeId);
        if (theme is null) return;
        var ids = _packages[theme.PackageHash].Themes.Select(t => t.Id).ToHashSet();
        var package = _packages[theme.PackageHash];
        bool retainResources = _personal.Values.Any(p => p.State.SourceHash == theme.PackageHash) ||
            Directory.Exists(_personalRoot) && Directory.EnumerateFiles(_personalRoot, "*.draft.json").Any();
        Write(_state with
        {
            Packages = _state.Packages.Where(p => p.Hash != theme.PackageHash).ToList(),
            Bindings = _state.Bindings.Where(p => !ids.Contains(p.Value.ThemeId)).ToDictionary(),
            CategoryPreferences = _state.CategoryPreferences.Where(p => !ids.Contains(p.Key)).ToDictionary()
        });
        _packages.Remove(theme.PackageHash);
        _compiled.Clear();
        foreach (var key in _assets.Keys.Where(k => k.Hash == theme.PackageHash).ToArray()) _assets.Remove(key);
        if (retainResources) _retainedPackages[theme.PackageHash] = package;
        else File.Delete(PackagePath(theme.PackageHash));
    }

    public CompiledTheme? Compile(Guid config)
    {
        var binding = GetBinding(config);
        if (binding is null) return null;
        if (_compiled.TryGetValue(config, out var known) && known.Binding.ThemeId == binding.ThemeId &&
            known.Binding.Mode == binding.Mode) return known.Compiled;
        var theme = Themes.First(t => t.Id == binding.ThemeId);
        var compiled = Inspect(theme, binding.Mode, binding.Options);
        if (_compiled.Count >= 24) _compiled.Clear();
        _compiled[config] = (binding, compiled);
        return compiled;
    }

    public CompiledTheme? CompileOverride(Guid memberId, string themeId, string? mode)
    {
        var theme = Themes.FirstOrDefault(item => item.Id == themeId);
        if (theme is null) return null;
        var selectedMode = string.IsNullOrWhiteSpace(mode) ? theme.DefaultMode : mode;
        if (_compiled.TryGetValue(memberId,out var cached) && cached.Binding.ThemeId == themeId && cached.Binding.Mode == selectedMode)
            return cached.Compiled;
        var compiled = Inspect(theme,selectedMode);
        if (_compiled.Count >= 24) _compiled.Clear();
        _compiled[memberId] = (new(themeId,selectedMode,[]),compiled);
        return compiled;
    }

    public CompiledTheme Inspect(MapsforgeTheme theme, string mode, IReadOnlyDictionary<string, bool>? options = null)
    {
        var package = _personal.TryGetValue(theme.Id,out var owner)
            ? PersonalResources(owner.State)
            : GetPackage(theme.PackageHash) ?? FindSourcePackage(theme.PackageHash)
                ?? throw new InvalidDataException("主题资源包缺失。");
        return CompileWithPackage(theme,package,mode,options);
    }

    public CompiledTheme Preview(ThemeEditDocument edit,string mode,IReadOnlyDictionary<string,bool>? choices=null)
    {
        var theme=edit.Parse();
        return CompileWithPackage(theme,PersonalResources(edit.Source),mode,choices);
    }

    public ThemeEditDocument CreateIndependentCopy(MapsforgeTheme? theme, ThemeEditDocument? edit, string name)
    {
        if (edit is not null)
            return ThemeEditDocument.CopyIndependent(edit.Parse(), PersonalResources(edit.Source), name);
        if (theme is null) return ThemeEditDocument.Blank(name, ThemePackage.EmptyHash);
        var package = GetPackage(theme.PackageHash) ?? throw new InvalidDataException("主题资源包缺失。");
        return ThemeEditDocument.CopyIndependent(theme, package, name);
    }

    public MapsforgeTheme? ComparisonTheme(ThemeEditDocument edit) =>
        edit.Source.SourceThemeId.Length == 0 ? edit.Baseline() : OriginalTheme(edit.Source);

    public CompiledTheme PreviewComparison(ThemeEditDocument edit, string mode, IReadOnlyDictionary<string, bool>? options)
    {
        var theme = ComparisonTheme(edit);
        return theme is null ? Preview(edit, mode, options) : edit.Source.SourceThemeId.Length == 0
            ? CompileWithPackage(theme, PersonalResources(edit.Source), mode, options)
            : Inspect(theme, mode, options);
    }

    private CompiledTheme CompileWithPackage(MapsforgeTheme theme,ThemePackage package,string mode,
        IReadOnlyDictionary<string,bool>? options)
    {
        var compiled = ThemeMapLibreCompiler.Compile(theme, package, mode, options);
        var needed = compiled.Images.Select(image => image.Url[(image.Url.LastIndexOf('/') + 1)..]).ToHashSet();
        foreach (var reference in theme.AllRules.SelectMany(r => r.Instructions).Select(i => (string?)i.Xml.Attribute("src"))
            .OfType<string>().Distinct())
        {
            try
            {
                var asset = package.Resolve(theme, reference);
                if (needed.Contains(asset.Id)) _assets[(package.Hash, asset.Id)] = asset;
            }
            catch (Exception error) when (error is IOException or InvalidDataException or System.Xml.XmlException or ArgumentException) { }
        }
        return compiled;
    }

    public bool IsPersonal(string id) => _personal.ContainsKey(id);
    public ThemeEditDocument OpenPersonal(string id) => _personal.TryGetValue(id,out var item)
        ? new(item.State) : throw new InvalidDataException("个人主题不存在。");
    public ThemePackage PersonalResources(PersonalThemeState state) =>
        new(state.SourceHash==ThemePackage.EmptyHash ? null : FindSourcePackage(state.SourceHash)
            ?? throw new InvalidDataException("个人主题依赖的原始主题包缺失。"),state.Resources);

    public MapsforgeTheme? OriginalTheme(PersonalThemeState state) =>
        IsBuiltIn(state.SourceThemeId) ? BuiltInMapTheme.Theme :
        FindSourcePackage(state.SourceHash)?.Themes.FirstOrDefault(theme => theme.Id == state.SourceThemeId);

    private ThemePackage? FindSourcePackage(string hash)
    {
        if (_packages.TryGetValue(hash, out var package) || _retainedPackages.TryGetValue(hash, out package))
            return package;
        if (!Hex(hash) || !File.Exists(PackagePath(hash))) return null;
        package = new ThemePackage(PackagePath(hash), "个人主题资源");
        if (package.Hash != hash) return null;
        return _retainedPackages[hash] = package;
    }
    public IReadOnlyList<Guid> References(string id) => _state.Bindings.Where(p=>p.Value.ThemeId==id).Select(p=>p.Key).ToArray();
    public void SavePersonal(ThemeEditDocument document)
    {
        document.Validate(PersonalResources(document.Source));
        var state=document.Freeze(DateTimeOffset.Now);
        WritePersonal(PersonalPath(state.Id),state);
        _personal[state.Id]=(state,document.Parse());
        _compiled.Clear();
        document.MarkSaved(state);
        var draft=DraftPath(state.Id);
        if(File.Exists(draft)) File.Delete(draft);
    }

    public void SaveDraft(ThemeEditDocument document) => WritePersonal(DraftPath(document.Source.Id),document.Freeze());
    public bool HasDraft(string id) => File.Exists(DraftPath(id));
    public IReadOnlyList<ThemeRegistration> Drafts()
    {
        if(!Directory.Exists(_personalRoot))return [];
        var result=new List<ThemeRegistration>();
        foreach(var file in Directory.EnumerateFiles(_personalRoot,"*.draft.json"))
        {
            var id=Path.GetFileName(file).Replace(".draft.json","");
            if(!Guid.TryParseExact(id,"N",out _))continue;
            var doc=OpenDraft(id);
            result.Add(new(doc.Source.Id,doc.Source.Name));
        }
        return result;
    }
    public ThemeEditDocument OpenDraft(string id)
    {
        var state=JsonSerializer.Deserialize<PersonalThemeState>(File.ReadAllText(DraftPath(id))) ??
            throw new InvalidDataException("个人主题草稿无效。");
        if(state.Id!=id) throw new InvalidDataException("草稿标识无效。");
        return new(state with {Saved=null});
    }

    public void RemovePersonal(string id,string? replacement=null)
    {
        if (!_personal.ContainsKey(id)) return;
        var references=References(id);
        var bindings = new Dictionary<Guid, ThemeBinding>(_state.Bindings);
        if(references.Count>0)
        {
            var alternative=Themes.FirstOrDefault(t=>t.Id==replacement && t.Id!=id) ??
                throw new InvalidDataException("该主题仍由以下地图引用，需指定替代主题："+string.Join("、",references));
            foreach(var config in references) bindings[config]=new(alternative.Id,alternative.DefaultMode,[]);
        }
        Write(_state with { Bindings = bindings,
            CategoryPreferences = _state.CategoryPreferences.Where(item => item.Key != id).ToDictionary() });
        File.Delete(PersonalPath(id));
        File.Delete(DraftPath(id));
        _personal.Remove(id);
        _compiled.Clear();
    }

    public static void BackupPersonal(ThemeEditDocument document,string file) => WritePersonal(file,document.Freeze());
    public ThemeEditDocument RestoreBackup(string file)
    {
        if(new FileInfo(file).Length>64L*1024*1024) throw new InvalidDataException("主题备份超过 64 MiB。");
        var state=JsonSerializer.Deserialize<PersonalThemeState>(File.ReadAllText(file)) ??
            throw new InvalidDataException("个人主题备份无效。");
        var copy=new ThemeEditDocument(state with {Id=Guid.NewGuid().ToString("N"),Saved=null});
        SavePersonal(copy);
        return copy;
    }
    private static void WritePersonal(string file,PersonalThemeState state)
    {
        byte[] data=JsonSerializer.SerializeToUtf8Bytes(state);
        if(data.LongLength>64L*1024*1024) throw new InvalidDataException("主题历史或资源超过 64 MiB。");
        ThemeEditDocument.AtomicFile(file,temp=>File.WriteAllBytes(temp,data));
    }
    private string PersonalPath(string id) => Path.Combine(_personalRoot,RequirePersonalId(id)+".theme.json");
    private string DraftPath(string id) => Path.Combine(_personalRoot,RequirePersonalId(id)+".draft.json");
    private static string RequirePersonalId(string id) => Guid.TryParseExact(id,"N",out _) ? id :
        throw new InvalidDataException("个人主题标识无效。");

    public ThemePackage? GetPackage(string hash) => hash == ThemePackage.EmptyHash ? BuiltInMapTheme.Package : _packages.GetValueOrDefault(hash);
    public ThemeAsset? GetAsset(string hash, string id) => _assets.GetValueOrDefault((hash, id));
    private string PackagePath(string hash) => Path.Combine(_root, hash + ".zip");
    private static bool Hex(string value) => value.Length == 64 && value.All(Uri.IsHexDigit);

    private void Write(State state)
    {
        Directory.CreateDirectory(_root);
        var temp = _metadata + ".new";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(state));
            File.Move(temp, _metadata, overwrite: true);
            _state = state;
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    public sealed record State(List<ThemeRegistration> Packages, Dictionary<Guid, ThemeBinding> Bindings)
    {
        public Dictionary<string, Dictionary<string, Dictionary<string, bool>>> CategoryPreferences { get; init; } = [];
        public State() : this([], []) { }
    }
}
