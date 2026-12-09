using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using HikingGuide.Infrastructure.Maps.OfflineTiles;

namespace HikingGuide.App;

internal sealed class MountedCollectionWindow : Window
{
    private readonly TextBox name=new(){MinWidth=250};
    private readonly TextBox schemas=new(){MinWidth=230};
    private readonly TextBox fields=new(){MinWidth=230};
    private readonly ComboBox strategy=new(){ItemsSource=new[]{"优先级覆盖","区域拼接","全部叠加","专题叠加"},SelectedIndex=0,MinWidth=130};
    private readonly DataGrid grid=new(){AutoGenerateColumns=false,CanUserAddRows=false};
    private readonly Row[] rows;
    private readonly Guid id;
    private readonly TextBlock status=new(){TextWrapping=TextWrapping.Wrap};
    public MountedTileCollection? Result{get;private set;}

    public MountedCollectionWindow(MountedTileSource[] sources,MountedTileCollection? previous,bool copy)
    {
        id=previous is null||copy?Guid.NewGuid():previous.Id;
        Title=copy?"复制离线地图组合":previous is null?"新建离线地图组合":"编辑离线地图组合";
        Width=900;Height=535;MinWidth=720;WindowStartupLocation=WindowStartupLocation.CenterOwner;
        name.Text=previous?.Name??"";if(copy)name.Text+="（副本）";
        if(previous is not null)strategy.SelectedItem=previous.Strategy;
        schemas.Text=Pairs(previous?.Schema);fields.Text=Pairs(previous?.Fields);
        var known=previous?.Members.ToDictionary(m=>m.SourceId)??[];
        rows=sources.Select((file,index)=>new Row(file,known.GetValueOrDefault(file.Id),index)).ToArray();
        grid.ItemsSource=rows;
        grid.Columns.Add(new DataGridCheckBoxColumn{Header="加入",Binding=new Binding(nameof(Row.Use)),Width=55});
        grid.Columns.Add(new DataGridCheckBoxColumn{Header="启用",Binding=new Binding(nameof(Row.Enabled)),Width=55});
        grid.Columns.Add(new DataGridTextColumn{Header="地图",Binding=new Binding(nameof(Row.Name)),Width=new DataGridLength(2,DataGridLengthUnitType.Star),IsReadOnly=true});
        grid.Columns.Add(new DataGridTextColumn{Header="优先级",Binding=new Binding(nameof(Row.Priority)),Width=66});
        grid.Columns.Add(new DataGridTextColumn{Header="图层不透明度 %",Binding=new Binding(nameof(Row.Opacity)),Width=112});
        grid.Columns.Add(new DataGridCheckBoxColumn{Header="显示在等高线上方",Binding=new Binding(nameof(Row.AboveContours)),Width=128});
        grid.Columns.Add(new DataGridComboBoxColumn{Header="用途",SelectedItemBinding=new Binding(nameof(Row.Purpose)),
            ItemsSource=new[]{"基础地图","区域补充","专题叠加"},Width=100});
        var top=new WrapPanel{Margin=new Thickness(0,0,0,8)};
        top.Children.Add(new TextBlock{Text="名称",Margin=new Thickness(0,4,8,0)});top.Children.Add(name);
        top.Children.Add(new TextBlock{Text="重叠策略",Margin=new Thickness(16,4,8,0)});top.Children.Add(strategy);
        var bottom=new StackPanel();
        bottom.Children.Add(new TextBlock{Text="源图层和字段可以分别映射。每项用逗号分隔，例如 transportation=roads，highway=class。字段值也须符合主题规则。",TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,8,0,0)});
        var mappings=new WrapPanel{Margin=new Thickness(0,5,0,0)};
        mappings.Children.Add(new TextBlock{Text="外部图层=主题图层",Margin=new Thickness(0,5,8,0)});mappings.Children.Add(schemas);
        mappings.Children.Add(new TextBlock{Text="主题字段=外部字段",Margin=new Thickness(12,5,8,0)});mappings.Children.Add(fields);
        bottom.Children.Add(mappings);
        bottom.Children.Add(status);
        var buttons=new StackPanel{Orientation=Orientation.Horizontal,HorizontalAlignment=HorizontalAlignment.Right};
        var load=new Button{Content="推荐图层映射",MinWidth=100,Margin=new Thickness(4)};
        load.Click+=(_,_)=>Recommend();
        var reset=new Button{Content="重置映射",MinWidth=78,Margin=new Thickness(4)};
        reset.Click+=(_,_)=>schemas.Text=fields.Text="";
        var submit=new Button{Content="保存",IsDefault=true,MinWidth=80,Margin=new Thickness(4)};
        submit.Click+=(_,_)=>Commit();
        buttons.Children.Add(load);buttons.Children.Add(reset);buttons.Children.Add(submit);
        buttons.Children.Add(new Button{Content="取消",IsCancel=true,MinWidth=80,Margin=new Thickness(4)});
        bottom.Children.Add(buttons);
        var layout=new DockPanel{Margin=new Thickness(12)};
        DockPanel.SetDock(top,Dock.Top);DockPanel.SetDock(bottom,Dock.Bottom);
        layout.Children.Add(top);layout.Children.Add(bottom);layout.Children.Add(grid);Content=layout;
    }
    private void Recommend()
    {
        grid.CommitEdit(DataGridEditingUnit.Cell,true);grid.CommitEdit(DataGridEditingUnit.Row,true);
        var known=new Dictionary<string,string>(StringComparer.Ordinal)
        {["transportation"]="roads",["road"]="roads",["landcover"]="landcover",["landuse"]="landuse",
         ["water"]="water",["waterway"]="waterways",["building"]="buildings",["place"]="places",["poi"]="pois",["boundary"]="boundaries"};
        Dictionary<string,string> values;
        try{values=Parse(schemas.Text);}
        catch(FormatException error){status.Text=error.Message;return;}
        foreach(var layer in rows.Where(r=>r.Use).SelectMany(r=>r.Source.Info.Layers))
            if(known.TryGetValue(layer.Name,out var match))values.TryAdd(layer.Name,match);
        schemas.Text=Pairs(values);status.Text=$"已列出 {values.Count} 个可核对的图层映射。请另外核对字段含义。";
    }
    private static string Pairs(Dictionary<string,string>? values)=>values is null?"":string.Join(", ",values.Select(p=>$"{p.Key}={p.Value}"));
    private static Dictionary<string,string> Parse(string value)
    {
        var map=new Dictionary<string,string>(StringComparer.Ordinal);
        foreach(var item in value.Split([',','，'],StringSplitOptions.TrimEntries|StringSplitOptions.RemoveEmptyEntries))
        {
            var parts=item.Split('=',2,StringSplitOptions.TrimEntries);
            if(parts.Length!=2||parts.Any(string.IsNullOrWhiteSpace)||!map.TryAdd(parts[0],parts[1]))
                throw new FormatException($"映射「{item}」的格式或名称无效。");
        }
        return map;
    }
    private void Commit()
    {
        if(!grid.CommitEdit(DataGridEditingUnit.Cell,true)||!grid.CommitEdit(DataGridEditingUnit.Row,true))return;
        var selected=rows.Where(r=>r.Use).ToArray();
        if(string.IsNullOrWhiteSpace(name.Text)||selected.Length==0){status.Text="请输入名称并加入至少一份地图。";return;}
        if(selected.Any(r=>!double.IsFinite(r.Opacity)||r.Opacity is <0 or >100)){status.Text="不透明度须为 0–100。";return;}
        try
        {
            Result=new(id,name.Text.Trim(),selected.Select(r=>new MountedTileMember(r.Source.Id,r.Priority,r.Opacity/100,r.Enabled,r.AboveContours,r.Purpose)).ToArray(),
                (string)strategy.SelectedItem,Parse(schemas.Text),Parse(fields.Text));
            DialogResult=true;
        }
        catch(FormatException error){status.Text=error.Message;}
    }
    public sealed class Row(MountedTileSource source,MountedTileMember? previous,int index)
    {
        internal MountedTileSource Source{get;}=source;
        public string Name=>Source.Name;
        public bool Use{get;set;}=previous is not null;
        public bool Enabled{get;set;}=previous?.Enabled??true;
        public int Priority{get;set;}=previous?.Priority??index;
        public double Opacity{get;set;}=(previous?.Opacity??1)*100;
        public bool AboveContours{get;set;}=previous?.AboveContours??source.Info.Alpha==true;
        public string Purpose{get;set;}=previous?.Purpose??"基础地图";
    }
}
