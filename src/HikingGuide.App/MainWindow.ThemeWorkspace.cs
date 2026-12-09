using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using HikingGuide.Application.Maps;
using HikingGuide.Infrastructure.Maps.Themes;
using HikingGuide.Infrastructure.Projects;

namespace HikingGuide.App;

public partial class MainWindow
{
    private ThemeWorkspace? _themeWorkspace;
    internal ThemeWorkspace? ThemeWorkspaceForTest => _themeWorkspace;

    private void OnEditCurrentMapTheme(object sender, RoutedEventArgs e)
    {
        if (System.Windows.Application.Current is not App app) return;
        var settings = app.GlobalSettingsService;
        var stack = settings.Current.MapLayerStack;
        Guid? config = new[] { stack?.BaseSourceId, stack?.Overlay1Visible == true ? stack.Overlay1SourceId : null,
                stack?.Overlay2Visible == true ? stack.Overlay2SourceId : null }
            .Select(id => settings.Current.MapSources.FirstOrDefault(source => source.Id == id)?.VectorConfigurationId)
            .FirstOrDefault(id => id.HasValue);
        if (config is not { } id)
        {
            MessageBox.Show(this, "请先选择一个矢量地图作为底图或可见的叠加层。", "地物样式编辑器");
            return;
        }
        var binding = app.VectorThemes.GetBinding(id);
        var theme = app.VectorThemes.Themes.FirstOrDefault(item => item.Id == binding?.ThemeId);
        OpenThemeWorkspace(app.VectorThemes, settings, theme, binding?.Mode ?? "", new(binding?.Options ?? []), id);
    }

    internal void OpenThemeWorkspace(ThemeRegistry registry, IGlobalSettingsService settings,
        MapsforgeTheme? theme, string mode, Dictionary<string,bool> options, Guid? configurationId = null, bool returnToThemeManager = true)
    {
        if (_themeWorkspace is not null) return;
        if (MapPanel.Child is not MapView map || map.BridgeForAutomation is not { IsReady:true } bridge)
        {
            MessageBox.Show(this,"地图仍在初始化，请稍后打开编辑器。","主题编辑器");
            return;
        }
        string layoutFile=Path.Combine(new ApplicationDataPaths().RootDirectory,"VectorThemes","visual-editor-layout.json");
        var editorLayout=new ThemeWindowLayout(225,315,false);
        try
        {
            if(File.Exists(layoutFile)) editorLayout=JsonSerializer.Deserialize<ThemeWindowLayout>(File.ReadAllText(layoutFile)) ?? editorLayout;
        }
        catch(Exception error) when(error is IOException or UnauthorizedAccessException or JsonException) { }
        var oldLeft=ProjectPanelColumn.Width;
        var oldRight=PropertiesPanelColumn.Width;
        var oldLeftMin=ProjectPanelColumn.MinWidth;
        var oldRightMin=PropertiesPanelColumn.MinWidth;
        var oldBottom=BottomPanelRow.Height;
        var oldMin=BottomPanelRow.MinHeight;
        var oldMap=MapPanel.Visibility;
        var oldState=WindowState;
        var alignments=new[] {ProjectPanel.Visibility,PropertiesPanel.Visibility,BottomTabs.Visibility,
            ProjectPanelSplitter.Visibility,PropertiesPanelSplitter.Visibility,UpperBottomSplitter.Visibility};
        var menu=WindowPanels.Children.OfType<Menu>().FirstOrDefault();
        var oldMenu=menu?.Visibility;
        WindowState=editorLayout.Maximized ? WindowState.Maximized : oldState;
        ProjectPanel.Visibility=PropertiesPanel.Visibility=BottomTabs.Visibility=Visibility.Collapsed;
        ProjectPanelSplitter.Visibility=PropertiesPanelSplitter.Visibility=Visibility.Visible;
        UpperBottomSplitter.Visibility=Visibility.Collapsed;
        MapPanel.Visibility=Visibility.Visible;
        if(menu is not null) menu.Visibility=Visibility.Collapsed;
        ProjectPanelColumn.Width=new(Math.Clamp(editorLayout.Left,180,500));
        PropertiesPanelColumn.Width=new(Math.Clamp(editorLayout.Right,210,500));
        BottomPanelRow.MinHeight=0;
        BottomPanelRow.Height=new(0);
        var stack=settings.Current.MapLayerStack;
        var sourceIds = new[] { stack?.BaseSourceId,
            stack?.Overlay1Visible == true ? stack.Overlay1SourceId : null,
            stack?.Overlay2Visible == true ? stack.Overlay2SourceId : null };
        int slot = Array.FindIndex(sourceIds, id => id.HasValue && settings.Current.MapSources.Any(s =>
            s.Id == id && s.VectorConfigurationId.HasValue &&
            (!configurationId.HasValue || s.VectorConfigurationId == configurationId)));
        if (slot < 0)
            slot = Array.FindIndex(sourceIds, id => id.HasValue && settings.Current.MapSources.Any(s =>
                s.Id == id && s.VectorConfigurationId.HasValue));
        var workspace=new ThemeWorkspace(this,registry,settings,bridge,theme,mode,options,Math.Max(0,slot));
        _themeWorkspace=workspace;
        Grid.SetColumn(workspace.Left,0);
        Grid.SetColumn(workspace.Right,4);
        UpperPanels.Children.Add(workspace.Left);
        UpperPanels.Children.Add(workspace.Right);
        Grid.SetZIndex(workspace.Left,5);
        Grid.SetZIndex(workspace.Right,5);
        System.ComponentModel.CancelEventHandler closing=(_,e)=> {if(!workspace.CanClose()) e.Cancel=true;};
        Closing+=closing;
        bool exiting = false;
        workspace.CloseRequested+=async ()=>
        {
            if (exiting || !workspace.CanClose()) return;
            exiting = true;
            var returnConfiguration = configurationId ?? workspace.SelectedConfiguration();
            Closing-=closing;
            await workspace.DisposeAsync();
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(layoutFile)!);
                File.WriteAllText(layoutFile,JsonSerializer.Serialize(new ThemeWindowLayout(ProjectPanelColumn.ActualWidth,
                    PropertiesPanelColumn.ActualWidth,WindowState==WindowState.Maximized)));
            }
            catch(Exception error) when(error is IOException or UnauthorizedAccessException) { }
            UpperPanels.Children.Remove(workspace.Left);
            UpperPanels.Children.Remove(workspace.Right);
            ProjectPanel.Visibility=alignments[0];
            PropertiesPanel.Visibility=alignments[1];
            BottomTabs.Visibility=alignments[2];
            ProjectPanelSplitter.Visibility=alignments[3];
            PropertiesPanelSplitter.Visibility=alignments[4];
            UpperBottomSplitter.Visibility=alignments[5];
            if(menu is not null && oldMenu.HasValue)menu.Visibility=oldMenu.Value;
            MapPanel.Visibility=oldMap;
            ProjectPanelColumn.Width=oldLeft;
            PropertiesPanelColumn.Width=oldRight;
            ProjectPanelColumn.MinWidth=oldLeftMin;
            PropertiesPanelColumn.MinWidth=oldRightMin;
            BottomPanelRow.Height=oldBottom;
            BottomPanelRow.MinHeight=oldMin;
            WindowState=oldState;
            _themeWorkspace=null;
            if (returnToThemeManager)
            {
                _ = Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (IsLoaded && IsVisible) OpenMapManager(showThemes: true, configurationId: returnConfiguration);
                }));
            }
        };
        workspace.ToggleLeft=()=>Toggle(ProjectPanelColumn,workspace.Left,ProjectPanelSplitter,225);
        workspace.ToggleRight=()=>Toggle(PropertiesPanelColumn,workspace.Right,PropertiesPanelSplitter,320);
        workspace.Start();
        static void Toggle(ColumnDefinition column,FrameworkElement content,GridSplitter splitter,double defaultWidth)
        {
            bool show=content.Visibility!=Visibility.Visible;
            content.Visibility=splitter.Visibility=show?Visibility.Visible:Visibility.Collapsed;
            column.MinWidth=show?160:0;
            column.Width=new(show?defaultWidth:0);
        }
    }

    private sealed record ThemeWindowLayout(double Left,double Right,bool Maximized);
}
