using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace HikingGuide.Infrastructure.Maps.Themes;

public sealed record ThemeEditOperation(string Parent, int Position, string? Before, string? After);
public sealed record ThemeEditTransaction(string Description, DateTimeOffset Time, ThemeEditOperation[] Operations);
public sealed record PersonalThemeState(string Id, string Name, string SourceThemeId, string SourceHash, string XmlPath,
    string Xml, string OriginalXml, List<ThemeEditTransaction> History, int Position, DateTimeOffset? Saved,
    Dictionary<string, byte[]> Resources);

public sealed class ThemeEditDocument
{
    private static readonly XNamespace Editor = "urn:easyhiking:theme-edit";
    internal static readonly XName Identity = Editor + "id";
    internal static readonly XName Phase = Editor + "phase";
    internal const string MetadataMarker = "EasyHiking-style:";
    internal static readonly HashSet<string> PortableStyleMetadata = new(StringComparer.Ordinal)
    {
        "style-element", "style-source", "style-channel", "style-compound", "style-tag-count", "phase", "anchor", "rotation",
        "opacity", "stroke-opacity", "zoom-width", "base-source", "locus-display", "default-caption",
        "fallback-name", "icon-scale", "text-scale"
    };
    public static XName Extension(string name) => Editor + name;
    private readonly List<ThemeEditTransaction> _history;
    private int _position;
    private XDocument _xml;
    private Dictionary<string, XElement> _nodes = new(StringComparer.Ordinal);
    private string? _savedFingerprint;
    private MapsforgeTheme? _parsed;
    private MapsforgeTheme? _baseline;
    private List<ThemeEditOperation>? _pending;
    public PersonalThemeState Source { get; private set; }
    public IReadOnlyList<ThemeEditTransaction> History => _history;
    public int Position => _position;
    public bool CanUndo => _position > 0;
    public bool CanRedo => _position < _history.Count;
    public bool Dirty => Fingerprint() != _savedFingerprint;
    public XElement Root => _xml.Root!;

    public static ThemeEditDocument Copy(MapsforgeTheme original, string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var document = new XDocument(original.Original);
        AssignNewIds(document.Root!);
        string source = document.ToString(SaveOptions.DisableFormatting);
        return new(new(Guid.NewGuid().ToString("N"), name.Trim(), original.Id, original.PackageHash,
            original.XmlPath, source, source, [], 0, null, new(StringComparer.OrdinalIgnoreCase)));
    }

    internal static ThemeEditDocument CopyIndependent(MapsforgeTheme original, ThemePackage package, string name)
    {
        var copy = Copy(original, name);
        var resources = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        foreach (string reference in References(original.Original))
        {
            var asset = package.Resolve(original, reference);
            resources.TryAdd(asset.Path, asset.Bytes);
        }
        return new(copy.Source with
        {
            SourceThemeId = "",
            SourceHash = ThemePackage.EmptyHash,
            Resources = resources
        });
    }

    public static ThemeEditDocument Blank(string name, string packageHash)
    {
        using var xml = new MemoryStream("<rendertheme xmlns='http://mapsforge.org/renderTheme' version='5' map-background='#ffffff'/>"u8.ToArray());
        return Copy(MapsforgeThemeParser.Parse(xml, "", name, packageHash, "theme.xml"), name);
    }

    public ThemeEditDocument(PersonalThemeState state)
    {
        Source = state with { Resources = new(state.Resources,StringComparer.OrdinalIgnoreCase) };
        _history = [..state.History];
        _position = state.Position;
        if (_position < 0 || _position > _history.Count) throw new InvalidDataException("历史位置无效。");
        _xml = ReadXml(state.Xml);
        Reindex();
        if (state.Saved.HasValue) _savedFingerprint = Fingerprint();
    }

    public static string NodeId(XElement element) => (string?)element.Attribute(Identity) ?? "";
    public static string? GetPhase(XElement element) => (string?)element.Attribute(Phase);
    public XElement? Find(string id) => _nodes.GetValueOrDefault(id);
    public PersonalThemeState Freeze(DateTimeOffset? saved = null) =>
        Source with { Xml = Serialize(), History = [.._history], Position = _position, Saved = saved ?? Source.Saved,
            Resources = new(Source.Resources,StringComparer.OrdinalIgnoreCase) };

    public void MarkSaved(PersonalThemeState state)
    {
        Source = state;
        _savedFingerprint = Fingerprint();
    }

    public MapsforgeTheme Parse()
    {
        if (_parsed is not null) return _parsed;
        string xml = Serialize();
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(xml));
        return _parsed = MapsforgeThemeParser.Parse(stream, Source.Id, Source.Name, Source.SourceHash, Source.XmlPath,
            personal:true,editRevision:Fingerprint());
    }

    internal MapsforgeTheme Baseline()
    {
        if (_baseline is not null) return _baseline;
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(Source.OriginalXml));
        return _baseline = MapsforgeThemeParser.Parse(stream, Source.Id, Source.Name, Source.SourceHash,
            Source.XmlPath, personal: true, editRevision: "baseline");
    }

    public void UpdateAttribute(string id, XName attribute, string? value)
    {
        if (attribute == Identity) throw new InvalidDataException("规则标识由编辑器维护。");
        var current = Require(id);
        var next = new XElement(current);
        next.SetAttributeValue(attribute, string.IsNullOrWhiteSpace(value) ? null : value);
        Replace(id, next, "修改 " + attribute.LocalName);
    }

    public void UpdateAttributes(string id, IReadOnlyDictionary<XName,string?> attributes)
    {
        if (attributes.ContainsKey(Identity)) throw new InvalidDataException("规则标识由编辑器维护。");
        var next = new XElement(Require(id));
        foreach (var item in attributes)
            next.SetAttributeValue(item.Key, string.IsNullOrWhiteSpace(item.Value) ? null : item.Value);
        Replace(id,next,"更新属性");
    }

    public void UpdatePhase(string id, string? phase) => UpdateAttribute(id, Phase, phase);

    public void Add(string parentId, XElement element)
    {
        var parent = Require(parentId);
        var clone = new XElement(element);
        AssignNewIds(clone);
        Commit("新增 " + clone.Name.LocalName,[new(parentId,parent.Elements().Count(),null,NodeXml(clone))]);
    }

    public void Duplicate(string id)
    {
        var current = Require(id);
        var parent = current.Parent ?? throw new InvalidOperationException("不能复制根节点。");
        var clone = new XElement(current);
        AssignNewIds(clone);
        Commit("复制 " + current.Name.LocalName,[new(NodeId(parent),Index(current)+1,null,NodeXml(clone))]);
    }

    public void Remove(string id)
    {
        var current = Require(id);
        var parent = current.Parent ?? throw new InvalidOperationException("不能删除根节点。");
        Commit("删除 " + current.Name.LocalName,[new(NodeId(parent),Index(current),NodeXml(current),null)]);
    }

    public void Move(string id, string newParentId, int index)
    {
        var current = Require(id);
        var oldParent = current.Parent ?? throw new InvalidOperationException("不能移动根节点。");
        var target = Require(newParentId);
        if (target.AncestorsAndSelf().Contains(current)) throw new InvalidOperationException("不能移动到自己的子节点。");
        var xml = NodeXml(current);
        var maximum = target.Elements().Count() - (target == oldParent ? 1 : 0);
        Commit("移动 " + current.Name.LocalName,[
            new(NodeId(oldParent),Index(current),xml,null),
            new(newParentId,Math.Clamp(index,0,maximum),null,xml)]);
    }

    public void ReplaceXml(string id, string xml)
    {
        var next = ReadXml(xml).Root!;
        var current = Require(id);
        if (current.Name != next.Name) throw new InvalidDataException("编辑节点必须保留原来的元素名称。");
        next.SetAttributeValue(Identity, id);
        foreach (var node in next.Descendants().Where(element=>NodeId(element).Length==0))
            node.SetAttributeValue(Identity,Guid.NewGuid().ToString("N"));
        Replace(id,next,"应用 XML");
    }

    public void RestoreOriginal(string id)
    {
        var original = ReadXml(Source.OriginalXml).Root!.DescendantsAndSelf().FirstOrDefault(x=>NodeId(x)==id);
        if (original is not null) Replace(id,original,"恢复原始节点");
    }

    public void Rename(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        Source = Source with { Name=name.Trim() };
        _parsed = null;
    }

    public void Transaction(string description,Action edit)
    {
        if(_pending is not null){edit();return;}
        var before=new XDocument(_xml);
        var source=Source with {Resources=new(Source.Resources,StringComparer.OrdinalIgnoreCase)};
        _pending=[];
        try
        {
            edit();
            if(_pending.Count>0) Record(description,_pending.ToArray());
        }
        catch
        {
            _xml=before;
            Source=source;
            Reindex();
            _parsed=null;
            throw;
        }
        finally{_pending=null;}
    }

    public void Undo() { if (CanUndo) Apply(_history[--_position].Operations,false); }
    public void Redo() { if (CanRedo) Apply(_history[_position++].Operations,true); }
    public void Restore(int position)
    {
        if (position < 0 || position > _history.Count) throw new ArgumentOutOfRangeException(nameof(position));
        while (_position > position) Undo();
        while (_position < position) Redo();
    }

    public string AddResource(string name, Stream input)
    {
        string file = Path.GetFileName(name);
        var bitmap = ThemePackage.ReadPersonalImage(file,input);
        string relative = "user-icons/" + bitmap.Id[..16] + "-" + file;
        string absolute = ThemePackage.ResourcePath(Source.XmlPath,"file:"+relative);
        Source.Resources[absolute] = bitmap.Bytes;
        return "file:"+relative;
    }

    public XDocument ExportXml() => ExportXml(out _);

    private XDocument ExportXml(out bool menuReordered)
    {
        // Source-layer selection is a runtime rule. Keep contour/contour_ext selectors,
        // their category dependencies and ele labels in the portable Mapsforge XML.
        var copy = new XDocument(_xml);
        copy.Descendants().Where(node => (string?)node.Attribute(Extension("enabled")) == "false").Remove();
        menuReordered = OrderMenuForLocus(copy.Root!);
        foreach (var rule in copy.Root!.DescendantsAndSelf())
        {
            var attributes = rule.Attributes().Where(a => a.Name.Namespace == Editor &&
                PortableStyleMetadata.Contains(a.Name.LocalName)).ToArray();
            if (attributes.Length == 0) continue;
            var style = new XElement("style", attributes.Select(a => new XAttribute(a.Name.LocalName, a.Value)));
            var metadata = new XComment(MetadataMarker + Convert.ToBase64String(Encoding.UTF8.GetBytes(style.ToString(SaveOptions.DisableFormatting))));
            if (rule == copy.Root) rule.AddFirst(metadata);
            else rule.AddBeforeSelf(metadata);
        }
        copy.Descendants().Attributes().Where(a=>a.Name.Namespace==Editor ||
            a.IsNamespaceDeclaration && a.Value==Editor.NamespaceName).Remove();
        return copy;
    }

    private static bool OrderMenuForLocus(XElement root)
    {
        var ns = root.Name.Namespace;
        if (root.Element(ns + "stylemenu") is not { } menu) return false;
        var layers = menu.Elements(ns + "layer").ToArray();
        var byId = new Dictionary<string, XElement>(StringComparer.Ordinal);
        foreach (var layer in layers)
        {
            var id = (string?)layer.Attribute("id");
            if (string.IsNullOrWhiteSpace(id) || !byId.TryAdd(id, layer))
                throw new InvalidDataException("主题菜单有空白或重复的层 ID：" + id);
        }
        if ((string?)menu.Attribute("defaultvalue") is { } mode && !byId.ContainsKey(mode))
            throw new InvalidDataException("默认模式不存在：" + mode);

        var ordered = new List<XElement>(layers.Length);
        var visiting = new HashSet<XElement>();
        var emitted = new HashSet<XElement>();
        void Emit(XElement layer)
        {
            if (emitted.Contains(layer)) return;
            if (visiting.Count >= 64 || !visiting.Add(layer))
                throw new InvalidDataException("主题菜单有循环依赖或层级过深：" + (string?)layer.Attribute("id"));
            foreach (var dependency in MapsforgeThemeParser.MenuDependencies(layer))
            {
                if (!byId.TryGetValue(dependency, out var referenced))
                    throw new InvalidDataException("主题菜单引用了不存在的层：" + dependency);
                Emit(referenced);
            }
            visiting.Remove(layer);
            emitted.Add(layer);
            ordered.Add(layer);
        }
        foreach (var layer in layers) Emit(layer);
        bool reordered = !layers.SequenceEqual(ordered);
        if (reordered)
        {
            foreach (var layer in layers) layer.Remove();
            menu.Add(ordered);
        }
        var firstRule = root.Elements().FirstOrDefault(node => node.Name == ns + "rule" ||
            node.Name == ns + "hillshading");
        if (firstRule is not null && XNode.CompareDocumentOrder(firstRule, menu) < 0)
        {
            menu.Remove();
            firstRule.AddBeforeSelf(menu);
            reordered = true;
        }
        return reordered;
    }

    public IReadOnlyList<string> ExportZip(string file, ThemePackage package,
        Func<IReadOnlyDictionary<string, byte[]>>? readIconNotices = null)
    {
        var xml = ExportXml(out bool menuReordered);
        var diagnostics = Validate(package, xml, menuReordered);
        var resources = new Dictionary<string,ThemeAsset>(StringComparer.OrdinalIgnoreCase);
        int directoryLength = Source.XmlPath.LastIndexOf('/') + 1;
        foreach (var src in xml.Descendants().Attributes("src").Where(attribute => !string.IsNullOrWhiteSpace(attribute.Value)))
        {
            var asset = package.Resolve(Source.XmlPath, src.Value);
            resources.TryAdd(asset.Path,asset);
            // ZIP readers on Android use case-sensitive entry names and forward slashes.
            string entryPath = resources[asset.Path].Path;
            if (src.Value.Contains('\\') || ThemePackage.ResourcePath(Source.XmlPath, src.Value) != entryPath)
                src.Value = "file:" + entryPath[directoryLength..];
        }
        var notices = IconNotices(resources.Keys, readIconNotices);
        AtomicFile(file,temp=>{
            using var zip=ZipFile.Open(temp,ZipArchiveMode.Create);
            using (var writer=new StreamWriter(zip.CreateEntry(Source.XmlPath).Open(),new UTF8Encoding(false)))
                writer.Write(xml.ToString(SaveOptions.DisableFormatting));
            foreach(var asset in resources.Values)
            {
                using var destination=zip.CreateEntry(asset.Path).Open();
                destination.Write(asset.Bytes);
            }
            foreach (var (name, data) in notices)
            {
                using var destination = zip.CreateEntry("Vespucci-notices/" + name).Open();
                destination.Write(data);
            }
        });
        return diagnostics;
    }

    public void ExportStandaloneXml(string file, ThemePackage package,
        Func<IReadOnlyDictionary<string, byte[]>>? readIconNotices = null)
    {
        var xml = ExportXml(out bool menuReordered);
        Validate(package, xml, menuReordered);
        var assets = new Dictionary<string, ThemeAsset>(StringComparer.Ordinal);
        string directoryName = "theme-assets-" + Guid.NewGuid().ToString("N");
        foreach (var src in xml.Descendants().Attributes("src").Where(attribute => !string.IsNullOrWhiteSpace(attribute.Value)))
        {
            var asset = package.Resolve(Source.XmlPath, src.Value);
            string name = asset.Id + Path.GetExtension(asset.Path).ToLowerInvariant();
            assets.TryAdd(name, asset);
            src.Value = $"file:{directoryName}/{name}";
        }
        if (assets.Count != 0)
        {
            var notices = IconNotices(assets.Values.Select(asset => asset.Path), readIconNotices);
            string directory = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(file))!, directoryName);
            Directory.CreateDirectory(directory);
            foreach (var (name, asset) in assets)
            {
                using var destination = new FileStream(Path.Combine(directory, name), FileMode.CreateNew);
                destination.Write(asset.Bytes);
            }
            foreach (var (name, data) in notices)
                File.WriteAllBytes(Path.Combine(directory, "Vespucci-" + name), data);
        }
        AtomicFile(file, temp => xml.Save(temp));
    }

    private static IReadOnlyDictionary<string, byte[]> IconNotices(IEnumerable<string> paths,
        Func<IReadOnlyDictionary<string, byte[]>>? readIconNotices) =>
        readIconNotices is not null && paths.Any(path => Path.GetFileName(path).Contains("-vespucci-", StringComparison.OrdinalIgnoreCase))
            ? readIconNotices() : new Dictionary<string, byte[]>();

    public IReadOnlyList<string> Validate(ThemePackage package)
    {
        var xml = ExportXml(out bool menuReordered);
        return Validate(package, xml, menuReordered);
    }

    private IReadOnlyList<string> Validate(ThemePackage package, XDocument exported, bool menuReordered)
    {
        var theme = Parse();
        var root = theme.Original.Root!;
        if (theme.Version is not (4 or 5)) throw new InvalidDataException("Locus 主题导出支持 Mapsforge V4 和 V5。");
        var categories = theme.Menu.SelectMany(layer=>layer.Categories).ToHashSet(StringComparer.Ordinal);
        var diagnostics=new List<string>();
        if (menuReordered) diagnostics.Add("已按 Locus 的读取顺序排列模式菜单、父层和叠加类别。");
        if (exported.Descendants(root.Name.Namespace + "rule").Any(rule =>
            ((string?)rule.Attribute("k"))?.Split('|').Any(key => key is "contour" or "contour_ext") == true))
            diagnostics.Add("已保留地图自带等高线的规则、类别开关和高程标注。动态 DEM 等高线由软件单独设置。");
        foreach (var rule in theme.AllRules)
        {
            var node=rule.Xml;
            if ((string?)node.Attribute("e") is not ("node" or "way" or "any") ||
                string.IsNullOrWhiteSpace((string?)node.Attribute("k")) || string.IsNullOrWhiteSpace((string?)node.Attribute("v")))
                throw new InvalidDataException("规则需要有效 e、k、v：" + rule.Id);
            int Zoom(string key,int fallback)
            {
                if ((string?)node.Attribute(key) is not { } raw) return fallback;
                if (byte.TryParse(raw,out var value) && value<=127) return value;
                throw new InvalidDataException("缩放级别无效：" + rule.Id + " " + key);
            }
            if (Zoom("zoom-min",0)>Zoom("zoom-max",127)) throw new InvalidDataException("规则缩放范围颠倒：" + rule.Id);
        }
        foreach(var node in root.DescendantsAndSelf())
        {
            foreach(var extension in node.Attributes().Where(a=>a.Name.Namespace==Editor && a.Name!=Identity))
                diagnostics.Add("易行专用属性 "+extension.Name.LocalName+" 仅保存在个人主题工程："+NodeId(node));
            if ((string?)node.Attribute("cat") is { } cat && categories.Count>0 && !categories.Contains(cat))
                diagnostics.Add("类别没有菜单入口：" + cat);
            foreach(var a in node.Attributes().Where(a=>a.Name.LocalName is "stroke" or "fill" or "map-background"))
            {
                if (a.Value.StartsWith('#') && (a.Value.Length is not (4 or 7 or 9) || !a.Value[1..].All(Uri.IsHexDigit)))
                    throw new InvalidDataException("颜色无效：" + a.Value);
            }
        }
        foreach (var reference in References(exported)) package.Resolve(Source.XmlPath,reference);
        diagnostics.Add("Locus 的底图标签和渲染能力可能不同。分享或再分发前请核对原主题和资源授权。");
        return diagnostics.Distinct().ToArray();
    }

    private static IEnumerable<string> References(XDocument document) => document.Descendants().Attributes("src")
        .Select(a=>a.Value).Where(value=>!string.IsNullOrWhiteSpace(value)).Distinct(StringComparer.Ordinal);
    private string Serialize() => _xml.ToString(SaveOptions.DisableFormatting);
    private string Fingerprint() => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        Source.Name+"\n"+Serialize()+"\n"+string.Join("\n",Source.Resources.Keys.Order(StringComparer.Ordinal)))));
    private static XDocument ReadXml(string text)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(text));
        return MapsforgeThemeParser.Read(stream);
    }

    private static void AssignNewIds(XElement node)
    {
        foreach (var element in node.DescendantsAndSelf()) element.SetAttributeValue(Identity, Guid.NewGuid().ToString("N"));
    }

    private static string NodeXml(XElement node) => node.ToString(SaveOptions.DisableFormatting);
    private static int Index(XElement node) => node.ElementsBeforeSelf().Count();
    private XElement Require(string id) => Find(id) ?? throw new InvalidDataException("找不到编辑节点：" + id);

    private void Replace(string id, XElement replacement, string label)
    {
        var current=Require(id);
        if (XNode.DeepEquals(current,replacement)) return;
        Commit(label,[new(current.Parent is { } parent ? NodeId(parent) : "",Index(current),NodeXml(current),NodeXml(replacement))]);
    }

    private void Commit(string label, ThemeEditOperation[] edits)
    {
        Apply(edits,true);
        if(_pending is not null){_pending.AddRange(edits);return;}
        Record(label,edits);
    }

    private void Record(string label,ThemeEditOperation[] edits)
    {
        if (_position<_history.Count) _history.RemoveRange(_position,_history.Count-_position);
        _history.Add(new(label,DateTimeOffset.Now,edits));
        _position++;
    }

    private void Apply(ThemeEditOperation[] edits, bool forward)
    {
        var backup=new XDocument(_xml);
        try
        {
            foreach(var operation in forward ? edits : edits.Reverse())
            {
                var remove=forward ? operation.Before : operation.After;
                var insert=forward ? operation.After : operation.Before;
                XElement? next=insert is null ? null : ReadXml(insert).Root!;
                if(operation.Parent=="")
                {
                    Root.ReplaceWith(next ?? throw new InvalidDataException("根节点不能为空。"));
                }
                else
                {
                    var parent=Require(operation.Parent);
                    var at=parent.Elements().ElementAtOrDefault(operation.Position);
                    if(remove is not null)
                    {
                        if (at is null || NodeId(at)!=NodeId(ReadXml(remove).Root!))
                            throw new InvalidDataException("编辑历史与当前位置不一致。");
                        if(next is null) at.Remove();
                        else at.ReplaceWith(next);
                    }
                    else if(next is not null)
                    {
                        if(at is null) parent.Add(next);
                        else at.AddBeforeSelf(next);
                    }
                }
                Reindex();
            }
            _parsed=null;
        }
        catch
        {
            _xml=backup;
            Reindex();
            _parsed=null;
            throw;
        }
    }

    private void Reindex()
    {
        var index=new Dictionary<string,XElement>(StringComparer.Ordinal);
        foreach(var element in Root.DescendantsAndSelf())
        {
            string id=NodeId(element);
            if(!Guid.TryParseExact(id,"N",out _) || !index.TryAdd(id,element))
                throw new InvalidDataException("编辑节点的稳定标识缺失或重复。");
        }
        _nodes=index;
    }

    internal static void AtomicFile(string path, Action<string> write)
    {
        var parent=Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(parent);
        string temporary=Path.Combine(parent,Guid.NewGuid().ToString("N")+".tmp");
        try {write(temporary);File.Move(temporary,path,true);}
        finally {if(File.Exists(temporary)) File.Delete(temporary);}
    }
}
