using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using HikingGuide.Application.Maps;
using HikingGuide.Core.Models;
using HikingGuide.Infrastructure.Maps.OfflineTiles;
using Microsoft.Data.Sqlite;
using Microsoft.Win32;

namespace HikingGuide.App;

public partial class MountedMapsPanel : UserControl
{
    private MountedTileManifest manifest=new([],[]);
    private MountedTileCatalog Catalog=>((App)System.Windows.Application.Current).MountedCatalog;
    private IGlobalSettingsService? settings;
    private CancellationTokenSource? job;
    private Window Owner=>Window.GetWindow(this);
    public bool IsBusy=>job is not null;
    public void CancelCurrent()=>job?.Cancel();
    public MountedMapsPanel(){InitializeComponent();Loaded+=(_,_)=>Perform(()=>{manifest=Catalog.Read();Refresh();});}
    internal void Initialize(IGlobalSettingsService service)
    {
        settings = service;
        MountedMapColumnWidths.Attach(Sources, service, "Offline", Status);
    }
    private MountedTileSource[] Selected=>Sources.SelectedItems.OfType<MountedTileSource>().ToArray();
    private string[] Pick(bool multiple)
    {
        var picker=new OpenFileDialog{Filter="瓦片地图 (*.pmtiles;*.mbtiles)|*.pmtiles;*.mbtiles",Multiselect=multiple};
        return picker.ShowDialog(Owner)==true?picker.FileNames:[];
    }
    private static bool Expected(Exception e)=>e is IOException or UnauthorizedAccessException or JsonException or SqliteException or
        InvalidDataException or InvalidOperationException or NotSupportedException or ArgumentException or OverflowException;
    private void Record(string message)=>Status.Text=message;
    private void Perform(Action action){try{action();}catch(Exception e) when(Expected(e)){Record(e.Message);}}
    private void Refresh(Guid? selected=null)
    {
        var id=selected??(Collections.SelectedValue as Guid?);
        var fileId=(Sources.SelectedItem as MountedTileSource)?.Id;
        var rows=manifest.Sources.Select(file=>file with{DisplayName=UnifiedMapActions.Application.MountedMapName(file.Id,file.Name)}).ToArray();
        Sources.ItemsSource=rows;Sources.SelectedItem=rows.FirstOrDefault(file=>file.Id==fileId);
        Collections.ItemsSource=manifest.Collections;
        Collections.SelectedValue=id;
        if(Collections.SelectedIndex<0&&manifest.Collections.Length>0)Collections.SelectedIndex=0;
    }
    private void Save(MountedTileManifest state,Guid? selected=null)
    {
        Catalog.Save(state);manifest=state;Refresh(selected);
        if(settings is not null)_=UnifiedMapActions.Application.RefreshMapRegistryAsync(settings);
    }
    private void OpenUnified(object sender,RoutedEventArgs e) => UnifiedMapActions.ShowWindow(this,settings,UnifiedMapFormat.PmTiles);
    private void OnSourceContext(object sender,System.Windows.Input.MouseButtonEventArgs e) => UnifiedMapActions.SelectContextRow(sender,e);
    private void OnSourceDoubleClick(object sender,System.Windows.Input.MouseButtonEventArgs e)
    {
        if(UnifiedMapActions.IsNameCell(e))RenameMounted(sender,e);
        else OnDetails(sender,e);
    }
    private async void RenameMounted(object sender,RoutedEventArgs e)
    {
        if(Selected is not [var file])return;
        await UnifiedMapActions.RenameAsync(this,settings,file.Id,file.Name);
        Refresh();
    }
    private async void OnAdd(object sender,RoutedEventArgs e)
    {
        var paths=Pick(true);
        await ImportAsync(paths,newName:PromptNewName(paths));
    }
    private string? PromptNewName(string[] paths) =>
        paths is [var path] && manifest.Sources.All(file=>!file.Path.Equals(path,StringComparison.OrdinalIgnoreCase))
            ? UnifiedMapActions.AskName(Owner,Path.GetFileNameWithoutExtension(Path.TrimEndingDirectorySeparator(path)),"挂载离线地图") : null;
    private async void OnXyz(object sender,RoutedEventArgs e)
    {
        var picker=new OpenFolderDialog{Title="选择 Z/X/Y 瓦片目录",Multiselect=true};
        if(picker.ShowDialog(Owner)!=true)return;
        bool tms=MessageBox.Show(Owner,"此目录采用 TMS 行号吗？普通 XYZ 目录请选择「否」。","瓦片目录坐标",
            MessageBoxButton.YesNo,MessageBoxImage.Question,MessageBoxResult.No)==MessageBoxResult.Yes;
        await ImportAsync(picker.FolderNames,tms:tms,newName:PromptNewName(picker.FolderNames));
    }
    private async void OnFolder(object sender,RoutedEventArgs e)
    {
        var picker=new OpenFolderDialog{Title="扫描文件夹顶层的 PMTiles 和 MBTiles",Multiselect=true};
        if(picker.ShowDialog(Owner)!=true)return;
        await ScanAsync(manifest.Folders.Concat(picker.FolderNames).Distinct(StringComparer.OrdinalIgnoreCase).ToArray());
    }
    private async void OnScan(object sender,RoutedEventArgs e)=>await ScanAsync(manifest.Folders);
    private async Task ScanAsync(string[] folders)
    {
        try
        {
            var paths=folders.Where(Directory.Exists).SelectMany(p=>Directory.EnumerateFiles(p))
                .Where(p=>Path.GetExtension(p).ToLowerInvariant() is ".pmtiles" or ".mbtiles").ToArray();
            await ImportAsync(paths,folders:folders);
        }
        catch(Exception e)when(Expected(e)){Record(e.Message);}
    }
    internal async Task ImportAsync(string[] paths,bool tms=false,string[]? folders=null,string? newName=null)
    {
        if(IsBusy||paths.Length==0&&folders is null)return;
        job=new();IsEnabled=false;
        var sources=manifest.Sources.ToList();
        var collections=manifest.Collections.ToList();
        int count=0,failed=0;
        string? lastFailure=null;
        try
        {
            foreach(string path in paths.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                job.Token.ThrowIfCancellationRequested();
                if(sources.Any(s=>s.Path.Equals(path,StringComparison.OrdinalIgnoreCase)))continue;
                Status.Text=$"正在验证 {Path.GetFileName(path)}…";
                try
                {
                    var verified=await MountedTileCatalog.VerifyAsync(path,tms,token:job.Token);
                    sources.Add(verified);
                    count++;Record($"已验证 {verified.Name} · {verified.Info.Format} · {verified.Info.EncodingName}");
                }
                catch(Exception e)when(Expected(e)){failed++;lastFailure=$"{Path.GetFileName(path)} · {e.Message}";}
            }
            if(count>0||folders is not null)Save(new(sources.ToArray(),collections.ToArray()){Folders=folders??manifest.Folders});
            if (count==1 && newName is not null && settings is not null &&
                sources.FirstOrDefault(file=>file.Path.Equals(paths[0],StringComparison.OrdinalIgnoreCase)) is {} added)
            {
                await UnifiedMapActions.Application.RenameMountedMapAsync(settings,added.Id,newName);
                Refresh();
            }
            Status.Text=$"验证通过 {count} 项，失败 {failed} 项。"+(lastFailure is null?"":$" 最近失败：{lastFailure}");
        }
        catch(OperationCanceledException){Record("已取消验证。");}
        catch(Exception e)when(Expected(e)){Record(e.Message);}
        finally{job.Dispose();job=null;IsEnabled=true;}
    }

    private void OnToggle(object sender,RoutedEventArgs e)=>Perform(()=>
    {
        var ids=Selected.Select(s=>s.Id).ToHashSet();
        Save(manifest with{Sources=manifest.Sources.Select(s=>ids.Contains(s.Id)?s with{Enabled=!s.Enabled}:s).ToArray()});
    });
    private void OnRemove(object sender,RoutedEventArgs e)=>Perform(()=>
    {
        var selected=Selected;
        if(selected.Length==0)return;
        var ids=selected.Select(s=>s.Id).ToHashSet();
        var paths=MountedMapRemoval.Confirm(Owner,ids,selected.Select(s=>s.Path));
        if(paths is null)return;
        Save(manifest with{Sources=manifest.Sources.Where(s=>!ids.Contains(s.Id)).ToArray(),
            Collections=manifest.Collections.Select(c=>c with{Members=c.Members.Where(m=>!ids.Contains(m.SourceId)).ToArray()}).ToArray()});
        Status.Text=MountedMapRemoval.Recycle(Owner,paths);
    });
    private void OnDetails(object sender,RoutedEventArgs e)
    {
        if(Sources.SelectedItem is not MountedTileSource s)return;
        var groups=manifest.Collections.Where(c=>c.Members.Any(m=>m.SourceId==s.Id)).ToArray();
        var themes=((App)System.Windows.Application.Current).VectorThemes;
        var lines=groups.Select(c=>themes.GetBinding(c.Id) is {} selected&&s.Info.IsVector?
            $"{c.Name} · {themes.Themes.FirstOrDefault(theme=>theme.Id==selected.ThemeId)?.Name}":c.Name);
        Show(s.Name,$"{s.Path}\n{s.Info.Format} · {s.Info.EncodingName} · {s.Info.ZoomText} · {s.Info.TileSize} px\n{s.Transparency}\n覆盖 {s.Coverage}\n"+
            $"组合与主题 {string.Join("、",lines)}\n指纹 {s.Fingerprint}\n\n"+
            $"中心 {string.Join(", ",s.Info.Center)}\n{s.Info.Attribution}\n"+
            string.Join("\n",s.Info.Diagnostics.Concat(s.Info.Layers.Select(l=>$"{l.Name} · "+
                string.Join(", ",l.Fields.Select(key=>l.FieldTypes.TryGetValue(key,out var kind)?$"{key} ({kind})":key))))));
    }
    private void OnCache(object sender,RoutedEventArgs e)
    {
        var service=((App)System.Windows.Application.Current).MountedTiles;
        if(MessageBox.Show(Owner,"瓦片在有界内存中缓存。源文件的原始瓦片直接按需读取。是否清除内存瓦片缓存？",
            "离线地图缓存",MessageBoxButton.YesNo,MessageBoxImage.Question)==MessageBoxResult.Yes)service?.ClearMemory();
    }
    private void OnNew(object sender,RoutedEventArgs e)=>Edit(null,false);
    private void OnEdit(object sender,RoutedEventArgs e){if(Collections.SelectedItem is MountedTileCollection c)Edit(c,false);}
    private void OnCopy(object sender,RoutedEventArgs e){if(Collections.SelectedItem is MountedTileCollection c)Edit(c,true);}
    private void Edit(MountedTileCollection? original,bool copy)=>Perform(()=>
    {
        var dialog=new MountedCollectionWindow(manifest.Sources,original,copy){Owner=Owner};
        if(dialog.ShowDialog()==true&&dialog.Result is {} result)
            Save(manifest with{Collections=manifest.Collections.Where(c=>c.Id!=result.Id).Append(result).ToArray()},result.Id);
    });
    private async void OnDelete(object sender,RoutedEventArgs e)
    {
        if(Collections.SelectedItem is not MountedTileCollection c||settings is null)return;
        if(MessageBox.Show(Owner,$"移除组合「{c.Name}」？","移除组合",MessageBoxButton.YesNo)!=MessageBoxResult.Yes)return;
        try
        {
            Save(manifest with{Collections=manifest.Collections.Where(collection=>collection.Id!=c.Id).ToArray()});
            settings.Current.MapSources.RemoveAll(s=>s.OfflineCollectionId==c.Id);
            await SaveSettingsAsync();
        }
        catch(Exception ex)when(Expected(ex)){Record(ex.Message);}
    }
    private async Task SaveSettingsAsync()
    {
        if(settings is null)return;
        settings.Current.MapLayerStack=MapLayerStackService.Normalize(settings.Current.MapLayerStack,settings.Current.MapSources);
        await settings.SaveAsync();settings.NotifyMapSettingsChanged();
    }
    private void Show(string title,string text)=>
        new Window{Title=title,Owner=Owner,Width=760,Height=440,WindowStartupLocation=WindowStartupLocation.CenterOwner,
            Content=new TextBox{IsReadOnly=true,TextWrapping=TextWrapping.Wrap,Margin=new Thickness(10),Text=text,
                VerticalScrollBarVisibility=ScrollBarVisibility.Auto}}.ShowDialog();
}
