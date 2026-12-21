using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using HikingGuide.App.ViewModels;
using HikingGuide.Infrastructure.Elevation;

namespace HikingGuide.App;

/// <summary>仅安装版首次正常启动自动显示；不代替用户选择目录、发起下载或确认高程来源。</summary>
public sealed class FirstRunSetupWindow : Window
{
    private readonly App _host;
    private readonly MapViewModel _map;
    private readonly ComboBox _dem = new() { MinWidth = 350, DisplayMemberPath = "Name", SelectedValuePath = "Id", Margin = new(0,8,0,12) };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Margin = new(0,8,0,8) };
    private bool _saving, _closeApproved;
    internal event Action<Window>? StepOpened;
    internal event Action? DemSelectionReady;
    private bool _routingVisited;
    private static Button FooterButton(string label) => new() { Content = label, Padding = new(16,6,16,6), Margin = new(6) };
    internal Button FinishButton { get; } = FooterButton("下一步：BRouter");

    public FirstRunSetupWindow(Window owner,MapViewModel map)
    {
        _host=(App)System.Windows.Application.Current;_map=map;Owner=owner;
        Title="首次使用设置向导";Width=760;Height=450;MinWidth=650;MinHeight=400;WindowStartupLocation=WindowStartupLocation.CenterOwner;
        var panel=new StackPanel{Margin=new(22)};Content=new ScrollViewer{Content=panel,VerticalScrollBarVisibility=ScrollBarVisibility.Auto};
        panel.Children.Add(new TextBlock{Text="准备 DEM 高程与 BRouter 路由数据",FontSize=21,FontWeight=FontWeights.Bold,Margin=new(0,0,0,12)});
        panel.Children.Add(new TextBlock{Text="关闭高程设置窗口后，请先在下方确认统一地图 DEM，再点击“下一步：BRouter”。也可稍后从“设置”菜单重新打开向导。",TextWrapping=TextWrapping.Wrap});
        var buttons=new WrapPanel{Margin=new(0,12,0,8)};panel.Children.Add(buttons);
        Add(buttons,"1．挂载离线高程…",()=>OpenDem());
        if(_host.DemCatalog.Online!=null)Add(buttons,"设置在线高程数据库…",()=>OpenDem(true));
        Add(buttons,"2．导入或下载 BRouter 数据…",OpenRouting);
        panel.Children.Add(new TextBlock{Text="统一地图DEM（3D地形、等高线与阴影共用）：",FontWeight=FontWeights.Bold});panel.Children.Add(_dem);
        panel.Children.Add(new TextBlock{Text="不挂载离线高程时，可点击“设置在线高程数据库”，保存后在上方选择“自动高程”或已启用的在线来源。在线获取数据会使用网络流量。此选择只用于地图显示，不改变攻略高程来源。",TextWrapping=TextWrapping.Wrap});
        panel.Children.Add(_status);
        var footer=new System.Windows.Controls.Primitives.UniformGrid{Rows=1,Columns=2,HorizontalAlignment=HorizontalAlignment.Right};
        panel.Children.Add(footer);
        foreach(var button in new[]{FooterButton("稍后设置"),FinishButton})
        {
            footer.Children.Add(button);
            button.Click+=async(_,_)=>{
                if(button==FinishButton&&!_routingVisited)OpenRouting();
                else await FinishAsync();
            };
        }
        Loaded+=(_,_)=>Dispatcher.BeginInvoke(new Action(()=>
        {
            if(!IsVisible)return;
            OpenDem();if(!IsVisible)return;
            _dem.Focus();
            DemSelectionReady?.Invoke();
        }),DispatcherPriority.Background);
        Closing+=async(_,e)=>{if(_closeApproved)return;e.Cancel=true;await FinishAsync();};
        RefreshDem();
    }
    private static void Add(Panel panel,string text,Action action)
    {var b=new Button{Content=text,Padding=new(10,6,10,6),Margin=new(0,0,8,0)};b.Click+=(_,_)=>action();panel.Children.Add(b);}
    private void RefreshDem()
    {
        var settings=_host.GlobalSettingsService.Current;
        var selected=_dem.SelectedValue as Guid? ?? settings.Terrain3D?.TerrainDemDatabaseId ?? settings.OfflineTerrain.DemDatabaseId;
        var choices=_host.DemCatalog.Sources.Where(d=>d.Status==DemDatabaseStatus.Ready).ToArray();
        var local=choices.Where(d=>d.Id!=OnlineDem.Auto&&!OnlineDem.Remote(d.Id)).ToArray();
        _dem.ItemsSource=choices;_dem.SelectedValue=selected;
        if(_dem.SelectedIndex<0&&local.Length==1)_dem.SelectedValue=local[0].Id;
        _status.Text=_host.DemCatalog.Online?.Policy switch
        {
            null=>"在线高程服务不可用，请挂载离线高程。",
            {Mode:2} or {Map:false,Aws:false}=>"当前未启用在线来源。需要联网时，请启用来源并选择允许在线查询的模式。",
            {Offline:true} or {Fetch:false}=>"当前不会自动联网获取高程，仅使用已有数据。请在在线高程设置中检查离线和下载选项。",
            _=>"请选择统一地图 DEM。默认开启等高线和 30% 强度的地形阴影。"
        };
    }
    private void OpenDem(bool online=false)
    {
        var dialog=new DemDatabaseWindow(_host.DemCatalog){Owner=this,Title="首次设置 1/2：配置 DEM 高程数据"};
        if(_host.DemCatalog.Online!=null)
        {
            var tabs=dialog.pages;
            dialog.Content=null;
            var layout=new DockPanel();
            var hint=new DockPanel{Margin=new(10)};
            var link=new Button{Content="设置在线高程数据库…",Padding=new(10,5,10,5),Margin=new(12,0,0,0)};
            link.Click+=(_,_)=>tabs.SelectedIndex=1;
            DockPanel.SetDock(link,Dock.Right);
            hint.Children.Add(link);
            hint.Children.Add(new TextBlock{Text="不挂载离线高程？可直接设置在线高程数据库。启用来源并点击“保存设置”，关闭本窗口后回到向导选择统一地图 DEM。",TextWrapping=TextWrapping.Wrap,VerticalAlignment=VerticalAlignment.Center});
            DockPanel.SetDock(hint,Dock.Top);
            layout.Children.Add(hint);layout.Children.Add(tabs);dialog.Content=layout;
            tabs.SelectedIndex=online?1:0;
        }
        StepOpened?.Invoke(dialog);dialog.ShowDialog();RefreshDem();
        if(Owner is MainWindow window)window.RefreshP8Sources();
    }
    private void OpenRouting()
    {
        if(_host.BRouterController is null)
        {
            _status.Text="BRouter 暂不可用，可以先完成高程设置。";
            _routingVisited=true;FinishButton.Content="完成设置";
            return;
        }
        var dialog=new BRouterSettingsWindow(_host.BRouterController){Owner=this,Title="首次设置 2/2：BRouter 导入或下载路由数据"};
        dialog.ProgressText.Text="已有rd5文件请使用“导入已有BRouter路由数据”；没有数据可选择中国70瓦片范围或手动选择世界范围。下载需要您确认。完成后关闭本窗口。";
        StepOpened?.Invoke(dialog);dialog.ShowDialog();
        _routingVisited=true;
        FinishButton.Content="完成设置";
        _status.Text="点击“完成设置”保存统一地图 DEM。您也可以重新打开上方的设置窗口。";
    }
    internal async Task FinishAsync()
    {
        if(_saving||_closeApproved)return;_saving=true;
        var settings=_host.GlobalSettingsService.Current;var old=settings.OfflineTerrain;var oldTerrain=settings.Terrain3D;var wasCompleted=settings.FirstRunSetupCompleted;
        try
        {
            if(_dem.SelectedValue is Guid id){settings.Terrain3D=(settings.Terrain3D??new()) with{TerrainDemDatabaseId=id};settings.OfflineTerrain=old with{DemDatabaseId=id};}
            settings.FirstRunSetupCompleted=true;
            await _host.GlobalSettingsService.SaveAsync();
            try { await _map.ApplyGlobalMapLayersAsync(true); }
            catch(Exception error){_host.LoggingService.Error(error,"初始设置已保存，地图图层暂未刷新");}
            _closeApproved=true;await Dispatcher.InvokeAsync(Close,DispatcherPriority.Background);
        }
        catch(Exception error)
        {
            settings.FirstRunSetupCompleted=wasCompleted;settings.OfflineTerrain=old;settings.Terrain3D=oldTerrain;
            _status.Text="设置尚未保存，请重试："+error.Message;
        }
        finally{_saving=false;}
    }
}

