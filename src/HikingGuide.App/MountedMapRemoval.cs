using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using HikingGuide.Infrastructure.Maps.GeoDesk;
using HikingGuide.Application.Maps;
using HikingGuide.Infrastructure.Projects;

namespace HikingGuide.App;

internal static class MountedMapRemoval
{
    internal static string[]? Confirm(Window? owner, IEnumerable<Guid> ids, IEnumerable<string?> paths,
        string? extraInstructions = null)
    {
        var content = new StackPanel { Margin = new Thickness(16) };
        content.Children.Add(new TextBlock
        {
            Text = "默认仅移除挂载。勾选要一并移到 Windows 回收站的文件或目录。" + extraInstructions,
            TextWrapping = TextWrapping.Wrap
        });
        var choices = new StackPanel { Margin = new Thickness(0, 8, 0, 8) };
        var candidates = paths.OfType<string>().Where(path => File.Exists(path) || Directory.Exists(path))
            .Distinct(StringComparer.OrdinalIgnoreCase).Select(path => new CheckBox
            {
                Content = new TextBlock { Text = path, TextWrapping = TextWrapping.Wrap },
                Tag = path,
                Margin = new Thickness(0, 3, 0, 3)
            }).ToArray();
        foreach (var candidate in candidates) choices.Children.Add(candidate);
        if (candidates.Length > 0)
            content.Children.Add(new ScrollViewer { Content = choices, MaxHeight = 190, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        var combinations = UnifiedMapActions.Application.AffectedMapCombinations(ids);
        if (combinations.Length > 0)
            content.Children.Add(new TextBlock { Text = "受影响的组合：" + string.Join("、", combinations), TextWrapping = TextWrapping.Wrap });

        var confirm = new Button { Content = "仅移除挂载", IsDefault = true, Padding = new Thickness(12, 4, 12, 4) };
        var cancel = new Button { Content = "取消", IsCancel = true, Padding = confirm.Padding, Margin = new Thickness(8, 0, 0, 0) };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        buttons.Children.Add(confirm);
        buttons.Children.Add(cancel);
        content.Children.Add(buttons);
        var dialog = new Window
        {
            Owner = owner, Title = "移除挂载", Content = content, Width = 580,
            SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false
        };
        foreach (var candidate in candidates)
        {
            candidate.Checked += UpdateButton;
            candidate.Unchecked += UpdateButton;
        }
        void UpdateButton(object sender, RoutedEventArgs e) =>
            confirm.Content = candidates.Any(choice => choice.IsChecked == true) ? "移除挂载并移到回收站" : "仅移除挂载";
        confirm.Click += (_, _) => dialog.DialogResult = true;
        return dialog.ShowDialog() == true
            ? candidates.Where(choice => choice.IsChecked == true).Select(choice => (string)choice.Tag).ToArray()
            : null;
    }

    internal static string Recycle(Window? owner, string[] paths,
        Func<string, IReadOnlyList<string>>? relatedFiles = null)
    {
        if (paths.Length == 0) return "已移除挂载。";
        string[] references;
        try
        {
            var app = UnifiedMapActions.Application;
            var catalog = new PbfMapCatalog(Path.Combine(new ApplicationDataPaths().RootDirectory, "pbf-map-catalog.json"),
                new GeoDeskTool(GeoDeskTool.DefaultPath));
            references = app.MapRegistry.Read().Files.Values.Select(file => file.Path)
                .Concat(catalog.Read().Sources.SelectMany(source =>
                    new[] { source.SourcePath, source.DatabasePath, source.PreviousDatabasePath, source.BuildLog }.OfType<string>()))
                .Where(path => !string.IsNullOrWhiteSpace(path)).Select(AbsolutePath).ToArray();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or JsonException)
        { return "已移除挂载，无法检查其他挂载的文件引用，源地图已保留。" + error.Message; }

        var failures = new List<string>();
        var recycled = 0;
        var pending = new Queue<(string Path, bool Related)>(paths.Select(path => (path, false)));
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (pending.TryDequeue(out var item))
        {
            var path = item.Path;
            if (!visited.Add(path)) continue;
            try
            {
                var fullPath = AbsolutePath(path);
                if (!File.Exists(fullPath) && !Directory.Exists(fullPath))
                    throw new IOException("找不到该文件或目录。");
                if (references.Any(reference => ContainsPath(fullPath, reference) || ContainsPath(reference, fullPath)))
                    throw new IOException("仍被其他挂载引用，已保留。");
                if ((File.GetAttributes(fullPath) & FileAttributes.ReparsePoint) != 0 ||
                    string.Equals(fullPath, Path.GetPathRoot(fullPath), StringComparison.OrdinalIgnoreCase))
                    throw new IOException("该路径为链接或驱动器根目录，已保留。");
                MoveToRecycleBin(fullPath);
                recycled++;
                if (!item.Related && relatedFiles is not null)
                    foreach (var related in relatedFiles(fullPath)) pending.Enqueue((related, true));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or COMException)
            { failures.Add($"{path}：{error.Message}"); }
        }
        if (failures.Count == 0) return $"已移除挂载，{recycled} 项已移到回收站。";
        MessageBox.Show(owner, string.Join(Environment.NewLine, failures), "未移到回收站", MessageBoxButton.OK, MessageBoxImage.Warning);
        return $"已移除挂载，{recycled} 项已移到回收站，{failures.Count} 项未移动。";
    }

    internal static IReadOnlyList<string> GolArtifacts(PbfMapSource source, string recycledPath, string? cacheParent)
    {
        if (!string.Equals(recycledPath, source.DatabasePath, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(recycledPath, source.PreviousDatabasePath, StringComparison.OrdinalIgnoreCase)) return [];
        var result = new List<string>();
        var log = Path.ChangeExtension(recycledPath, ".build.log");
        if (File.Exists(log) &&
            (string.Equals(log, source.BuildLog, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(recycledPath, source.PreviousDatabasePath, StringComparison.OrdinalIgnoreCase)) &&
            !HasReparsePoint(log))
            result.Add(log);
        var cacheSource = source with { DatabasePath = recycledPath };
        foreach (var directory in new[] { GeoDeskVectorTiles.CacheDirectory(cacheSource, cacheParent),
                     GeoDeskVectorTiles.CacheDirectory(cacheSource, null) }.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!Directory.Exists(directory) || HasReparsePoint(directory)) continue;
            var entries = Directory.GetFileSystemEntries(directory);
            var tiles = entries.Where(path => File.Exists(path) && !HasReparsePoint(path) &&
                System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(path),
                    @"^[0-9a-f]{64}-\d+-\d+-\d+\.mvt$", System.Text.RegularExpressions.RegexOptions.CultureInvariant)).ToArray();
            if (entries.Length == tiles.Length) result.Add(directory);
            else result.AddRange(tiles);
        }
        return result;
    }

    private static bool HasReparsePoint(string path)
    {
        for (var parent = path; parent is not null; parent = Path.GetDirectoryName(parent))
            if ((File.GetAttributes(parent) & FileAttributes.ReparsePoint) != 0) return true;
        return false;
    }

    private static string AbsolutePath(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static bool ContainsPath(string parent, string path) =>
        path.Equals(parent, StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith(Path.EndsInDirectorySeparator(parent) ? parent : parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    internal static void MoveToRecycleBin(string path)
    {
        IShellItem? source = null, parent = null, bin = null, recycled = null;
        ITransferSource? transfer = null;
        try
        {
            var itemId = typeof(IShellItem).GUID;
            Marshal.ThrowExceptionForHR(SHCreateItemFromParsingName(path, IntPtr.Zero, ref itemId, out source));
            source!.GetParent(out parent);
            var handlerId = new Guid("D5E346A1-F753-4932-B403-4574800E2498");
            var transferId = typeof(ITransferSource).GUID;
            parent.BindToHandler(IntPtr.Zero, ref handlerId, ref transferId, out transfer);
            var binId = new Guid("B7534046-3ECB-4C18-BE4E-64CD4CB7D6AC");
            Marshal.ThrowExceptionForHR(SHGetKnownFolderItem(ref binId, 0, IntPtr.Zero, ref itemId, out bin));
            transfer.RecycleItem(source, bin!, 0, out recycled);
            if (File.Exists(path) || Directory.Exists(path))
                throw new IOException("Windows 未将该项移到回收站。");
        }
        finally
        {
            foreach (var comObject in new object?[] { recycled, bin, transfer, parent, source })
                if (comObject is not null) Marshal.ReleaseComObject(comObject);
        }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHCreateItemFromParsingName(string path, IntPtr bindingContext, ref Guid id,
        out IShellItem? item);

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHGetKnownFolderItem(ref Guid folderId, uint flags, IntPtr token, ref Guid itemId,
        out IShellItem? item);

    [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        void BindToHandler(IntPtr bindingContext, ref Guid handler, ref Guid id, out ITransferSource transfer);
        void GetParent(out IShellItem parent);
    }

    [ComImport, Guid("00ADB003-BDE9-45C6-8E29-D09F9353E108"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ITransferSource
    {
        void Advise(IntPtr sink, out uint cookie);
        void Unadvise(uint cookie);
        void SetProperties(IntPtr properties);
        void OpenItem(IShellItem source, uint flags, ref Guid id, out IntPtr result);
        void MoveItem(IShellItem source, IShellItem destination, [MarshalAs(UnmanagedType.LPWStr)] string name, uint flags, out IShellItem result);
        void RecycleItem(IShellItem source, IShellItem destination, uint flags, out IShellItem? result);
    }
}
