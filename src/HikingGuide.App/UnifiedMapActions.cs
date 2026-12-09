using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using HikingGuide.Application.Maps;

namespace HikingGuide.App;

internal static class UnifiedMapActions
{
    internal static void OpenMapLocation(string? path, System.Windows.Controls.TextBlock status, string format)
    {
        if (string.IsNullOrWhiteSpace(path))
        { status.Text = $"请选择一个已挂载的 {format} 文件。"; return; }
        try
        {
            var folder = System.IO.Path.GetDirectoryName(path);
            if (!System.IO.Directory.Exists(folder))
            { status.Text = $"找不到所在文件夹：{folder}"; return; }
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(folder!) { UseShellExecute = true });
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or System.IO.IOException or ArgumentException or UnauthorizedAccessException)
        { status.Text = "无法打开所在文件夹：" + error.Message; }
    }

    public static App Application => (App)System.Windows.Application.Current;

    public static bool IsNameCell(MouseButtonEventArgs e)
    {
        for(var node=e.OriginalSource as DependencyObject;node is Visual;node=VisualTreeHelper.GetParent(node))
            if(node is DataGridCell cell)
                return cell.Column is DataGridBoundColumn { Binding: Binding binding } &&
                    binding.Path.Path is "Name" or "DisplayName";
        return false;
    }

    public static void SelectContextRow(object sender,MouseButtonEventArgs e)
    {
        if(sender is not DataGrid grid || e.OriginalSource is not DependencyObject input ||
            ItemsControl.ContainerFromElement(grid,input) is not DataGridRow row || row.IsSelected)return;
        grid.SelectedItem=row.Item;
    }

    public static void ShowWindow(FrameworkElement control, IGlobalSettingsService? settings, UnifiedMapFormat format)
    {
        if (settings is null) return;
        try { new UnifiedMapWindow(settings,format) { Owner=Window.GetWindow(control) }.ShowDialog(); }
        catch (Exception error) when (error is System.IO.IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            MessageBox.Show(Window.GetWindow(control),error.Message,"统一地图库",MessageBoxButton.OK,MessageBoxImage.Warning);
        }
    }

    public static string? AskName(Window? owner, string current, string title = "修改地图名称")
    {
        var input = new TextBox { Text=current,MinWidth=260,Margin=new(0,0,0,12) };
        var confirm = new Button { Content="确定",IsDefault=true,Padding=new(14,4,14,4),Margin=new(0,0,6,0) };
        var cancel = new Button { Content="取消",IsCancel=true,Padding=new(14,4,14,4) };
        var buttons = new StackPanel { Orientation=Orientation.Horizontal,HorizontalAlignment=HorizontalAlignment.Right };
        buttons.Children.Add(confirm);buttons.Children.Add(cancel);
        var content = new StackPanel { Margin=new(15) };
        content.Children.Add(new TextBlock { Text="地图显示名称",Margin=new(0,0,0,5) });
        content.Children.Add(input);content.Children.Add(buttons);
        var window = new Window { Owner=owner,Title=title,Content=content,SizeToContent=SizeToContent.WidthAndHeight,
            ResizeMode=ResizeMode.NoResize,WindowStartupLocation=WindowStartupLocation.CenterOwner,ShowInTaskbar=false };
        void Update() => confirm.IsEnabled=!string.IsNullOrWhiteSpace(input.Text);
        input.TextChanged+=(_,_)=>Update();
        confirm.Click+=(_,_)=>window.DialogResult=true;
        window.Loaded+=(_,_)=>{input.Focus();input.SelectAll();};
        Update();
        return window.ShowDialog()==true ? input.Text.Trim() : null;
    }

    public static async Task RenameAsync(FrameworkElement control, IGlobalSettingsService? settings, Guid id, string name)
    {
        if (settings is null || AskName(Window.GetWindow(control),name) is not {} selected || selected==name) return;
        try { await Application.RenameMountedMapAsync(settings,id,selected); }
        catch (Exception error) when (error is System.IO.IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            MessageBox.Show(Window.GetWindow(control),error.Message,"无法修改名称",MessageBoxButton.OK,MessageBoxImage.Warning);
        }
    }
}
