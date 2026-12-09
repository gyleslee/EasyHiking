using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using HikingGuide.App.ViewModels;
using HikingGuide.Infrastructure.Maps.Themes;

namespace HikingGuide.App;

public partial class App
{
    private async Task<bool> RunThemePresetSmokeAsync(MainWindow window, MainViewModel main, string output)
    {
        var checks = new Dictionary<string, bool>();
        string? failure = null;
        object? details = null;
        ThemeWorkspace? editor = null;
        try
        {
            for (int i = 0; i < 250 && !main.Map.IsReady; i++) await Task.Delay(100);
            if (!main.Map.IsReady) throw new InvalidOperationException("主题验收地图未就绪。");
            var source = VectorThemes.Themes.First(theme => theme.Name == "花间主题");
            window.OpenThemeWorkspace(VectorThemes, GlobalSettingsService, source, source.DefaultMode, [], returnToThemeManager: false);
            editor = window.ThemeWorkspaceForTest ?? throw new InvalidOperationException("主题编辑器未打开。");
            var folder = Path.GetDirectoryName(output)!;
            details = await editor.VerifyPresetWorkspaceAsync(checks, folder);
            await CaptureT10ElementAsync(editor.Right, System.Windows.Media.Brushes.White,
                Path.Combine(folder, "preset-library.png"), cropParentOffset: true);
        }
        catch (Exception error) { failure = error.ToString(); }
        finally
        {
            editor?.ClosePresetTestWorkspace();
            for (int i = 0; i < 20 && window.ThemeWorkspaceForTest is not null; i++) await Task.Delay(100);
        }
        if (failure is null)
        {
            try { await VerifyThemeNavigationAsync(window, checks); }
            catch (Exception error) { failure = error.ToString(); }
        }
        bool passed = failure is null && checks.Count >= 7 && checks.Values.All(value => value);
        await File.WriteAllTextAsync(output, JsonSerializer.Serialize(new { passed, checks, details, failure },
            new JsonSerializerOptions { WriteIndented = true }));
        return passed;
    }

    private async Task VerifyThemeNavigationAsync(MainWindow window, Dictionary<string, bool> checks)
    {
        var map = FavoritesPanel.Descendants<MapView>(window).Single();
        var shortcut = map.OpenThemeManagerButton;
        checks["主题管理紧邻地图管理"] = shortcut.Parent is ToolBar toolbar &&
            toolbar.Items.IndexOf(shortcut) == toolbar.Items.IndexOf(map.OpenMapManagerButton) + 1;
        _ = Dispatcher.BeginInvoke(new Action(() => shortcut.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent))));
        try
        {
            var manager = await WaitForManagerAsync();
            checks["工具栏直达主题管理"] = manager.LibraryTabs.SelectedItem == manager.VectorThemesTab;
            manager.UpdateLayout();
            foreach (var box in new[] { manager.BaseBox, manager.Overlay1Box, manager.Overlay2Box })
            {
                var presenter = FavoritesPanel.Descendants<ContentPresenter>(box)
                    .FirstOrDefault(element => Equals(element.Content, box.SelectionBoxItem));
                checks[$"{box.Name}选中文字垂直居中"] = presenter is not null && presenter.ActualHeight > 0 &&
                    Math.Abs(presenter.TranslatePoint(new Point(0, presenter.ActualHeight / 2), box).Y -
                        box.ActualHeight / 2) <= 2;
            }

            var selectedMap = manager.ThemePanel.Configurations.SelectedItem;
            FavoritesPanel.Descendants<Button>(manager.ThemePanel)
                .Single(button => Equals(button.Content, "打开主题编辑器"))
                .RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            for (int i = 0; i < 100 && window.ThemeWorkspaceForTest is null; i++) await Task.Delay(50);
            var editor = window.ThemeWorkspaceForTest ?? throw new InvalidOperationException("主题管理未打开编辑器。");
            FavoritesPanel.Descendants<Button>(editor.Left)
                .Single(button => Equals(button.Content, "退出编辑器"))
                .RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            var returned = await WaitForManagerAsync();
            returned.UpdateLayout();
            checks["退出编辑器返回主题管理"] = returned != manager &&
                returned.LibraryTabs.SelectedItem == returned.VectorThemesTab && window.ThemeWorkspaceForTest is null;
            checks["返回主题管理保留地图选择"] = selectedMap is not null &&
                Equals(returned.ThemePanel.Configurations.SelectedItem, selectedMap);
        }
        finally
        {
            var managers = Windows.OfType<MapSourceManagerWindow>().Where(manager => manager.IsVisible).ToArray();
            foreach (var manager in managers) manager.Close();
            for (int i = 0; i < 100 && managers.Any(manager => manager.IsVisible); i++) await Task.Delay(50);
        }

        async Task<MapSourceManagerWindow> WaitForManagerAsync()
        {
            for (int i = 0; i < 100; i++)
            {
                if (Windows.OfType<MapSourceManagerWindow>().FirstOrDefault(manager => manager.IsVisible) is { } manager)
                    return manager;
                await Task.Delay(50);
            }
            throw new InvalidOperationException("主题管理窗口未显示。");
        }
    }
}
