using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using HikingGuide.Application.TrackFiles;
using Microsoft.Win32;

namespace HikingGuide.App.LocalTracks;

internal sealed partial class LocalTrackPanel
{
    private Window? Owner => Window.GetWindow(this);
    private TrackFolder[] SelectedFolders() => _snapshot.Folders.Where(folder => _selectedFolderPaths.Contains(folder.Path)).ToArray();

    private ContextMenu FolderMenu()
    {
        var menu = new ContextMenu();
        void Fill()
        {
            menu.Items.Clear();
            var selected = SelectedFolders();
            var node = selected.Length == 1 ? selected[0] : null;
            var roots = selected.Where(folder => _state.Roots.Contains(folder.Path, LocalTrackIndex.Paths)).ToArray();
            AddItem(menu, "新建文件夹…", () => NewFolderAsync(node?.Path));
            AddItem(menu, "挂载文件夹…", () => { Mount(); return Task.CompletedTask; });
            AddItem(menu, selected.Length > 1 ? "批量重命名…" : "重命名…", () => RenameFoldersAsync(selected),
                selected.Length > 0 && selected.All(folder => folder.Available));
            AddItem(menu, roots.Length > 1 ? "批量移除挂载" : "移除挂载", () =>
            {
                foreach (var root in roots) _selectedFolderPaths.RemoveWhere(path => LocalTrackIndex.Contains(root.Path, path));
                _state.Roots.RemoveAll(path => roots.Any(folder => LocalTrackIndex.Paths.Equals(folder.Path, path)));
                SaveState(); QueueScan();
                return Task.CompletedTask;
            }, roots.Length > 0);
            AddItem(menu, "重新扫描", () => { QueueScan(); return Task.CompletedTask; });
            AddItem(menu, "删除（移动到回收站）", () => DeleteFoldersAsync(selected),
                selected.Length > 0 && selected.All(folder => folder.Available));
            AddItem(menu, "打开文件夹", () => OpenExplorerAsync(node!.Path), node is { Available: true });
            AddItem(menu, "复制文件夹路径", () => RunAsync("复制路径…", _ =>
            {
                Clipboard.SetText(string.Join(Environment.NewLine, selected.Select(folder => folder.Path)));
                SetStatus($"已复制 {selected.Length} 个文件夹的路径。");
                return Task.CompletedTask;
            }), selected.Length > 0);
            AddItem(menu, "属性", () =>
            {
                MessageBox.Show(Owner, string.Join("\n\n", selected.Select(folder =>
                    $"{folder.Path}\n当前文件夹 {folder.Direct} 个轨迹文件，含子文件夹 {folder.Recursive} 个")), "文件夹属性");
                return Task.CompletedTask;
            }, selected.Length > 0);
            AddItem(menu, selected.Length > 1 ? "检测所选文件夹重复轨迹…" : "检测当前文件夹重复轨迹…", () => DuplicateAsync(_snapshot.Files
                .Where(row => selected.Any(folder => LocalTrackIndex.Contains(folder.Path, row.Path))).ToArray(), false), selected.Length > 0);
            AddItem(menu, "检测所有挂载中的重复轨迹…", () => DuplicateAsync(_snapshot.Files, false), _snapshot.Files.Length > 1);
        }
        menu.Opened += (_, _) => Fill();
        return menu;
    }

    private ContextMenu RowMenu(DataGrid grid)
    {
        var menu = new ContextMenu();
        var rows = Selection(grid);
        var opposite = ReferenceEquals(grid, _a) ? _state.Right : _state.Left;
        if (rows.Length == 0) return menu;
        AddItem(menu, "在地图上显示", () => SetTrackVisibilityAsync(rows, true, fit: true));
        AddItem(menu, "在地图上隐藏", () => SetTrackVisibilityAsync(rows, false, fit: false),
            rows.Any(row => row.ShownOnMap || _transientTracks.Any(item => LocalTrackIndex.Paths.Equals(item.Path, row.Path))));
        menu.Items.Add(new Separator());
        AddProjectImports(menu, rows);
        menu.Items.Add(new Separator());
        AddItem(menu, "移动到旁边区域文件夹", () => TransferAsync(rows, opposite!, false), opposite is not null);
        AddItem(menu, "复制到旁边区域文件夹", () => TransferAsync(rows, opposite!, true), opposite is not null);
        AddItem(menu, "移动到文件夹…", () => PickTransferAsync(rows, false));
        AddItem(menu, "复制到文件夹…", () => PickTransferAsync(rows, true));
        AddItem(menu, "重命名…", () => RenameAsync(rows[0].Path, false), rows.Length == 1);
        AddItem(menu, "下载标注图片…", () => ExportImagesAsync(rows));
        AddItem(menu, "检测重复轨迹", () => DuplicateAsync(rows, true));
        AddItem(menu, "删除轨迹（移动到回收站）", () => DeleteRowsAsync(rows));
        AddItem(menu, "打开所在文件夹", () => OpenExplorerAsync(rows[0].Folder), rows.Length == 1);
        return menu;
    }

    private void AddProjectImports(ContextMenu menu, TrackIndexRow[] rows)
    {
        var projects = _main.LocalTrackProjectTargets();
        AddItem(menu, "导入到当前项目", () => ImportAsync(rows, projects.FirstOrDefault(project => project.Current)?.Id),
            projects.Any(project => project.Current));
        AddItem(menu, "导入到项目...", () =>
        {
            var selected = PickItem("导入到项目", projects, nameof(ViewModels.MainViewModel.LocalTrackProjectTarget.Label),
                projects.FirstOrDefault(project => project.Current));
            return selected is null ? Task.CompletedTask : ImportAsync(rows, selected.Id);
        }, projects.Length > 0);
    }

    private void Mount(Window? dialogOwner = null)
    {
        var picker = new OpenFolderDialog { Title = "选择轨迹文件夹", Multiselect = true };
        if (picker.ShowDialog(dialogOwner ?? Owner) != true) return;
        var ignored = 0;
        foreach (var path in picker.FolderNames)
        {
            var folder = LocalTrackIndex.FullPath(path);
            if (_state.Roots.Any(root => LocalTrackIndex.Contains(root, folder))) { ignored++; continue; }
            _state.Roots.RemoveAll(root => LocalTrackIndex.Contains(folder, root));
            _state.Roots.Add(folder);
            _state.Left ??= folder;
        }
        if (ignored > 0) SetStatus($"已跳过 {ignored} 个重复挂载目录。");
        SaveState(); QueueScan();
    }

    private Task NewFolderAsync(string? parent = null)
    {
        var picker = new OpenFolderDialog { Title = "选择新文件夹的上级目录" };
        parent ??= _state.Left;
        if (parent is not null && Directory.Exists(parent)) picker.InitialDirectory = parent;
        if (picker.ShowDialog(Owner) != true) return Task.CompletedTask;
        var name = PromptName("新建文件夹", "新文件夹");
        if (name is null) return Task.CompletedTask;
        return RunAsync("正在新建文件夹…", _ =>
        {
            LocalTrackOperations.RequireRealPath(picker.FolderName);
            var path = Path.Combine(picker.FolderName, CheckedName(name));
            if (Directory.Exists(path) || File.Exists(path)) throw new IOException("该名称已存在。");
            Directory.CreateDirectory(path);
            if (!_state.Roots.Any(root => LocalTrackIndex.Contains(root, path))) _state.Roots.Add(path);
            _state.Left = path;
            SaveState(); QueueScan();
            return Task.CompletedTask;
        });
    }

    private Task RenameAsync(string path, bool folder)
    {
        var name = PromptName("重命名", folder ? Path.GetFileName(path) : Path.GetFileNameWithoutExtension(path));
        if (name is null) return Task.CompletedTask;
        return RunAsync("正在重命名…", async _ =>
        {
            LocalTrackOperations.RequireRealPath(path);
            if (Path.GetDirectoryName(path) is not { } parent) throw new IOException("驱动器根目录无法重命名。");
            var target = Path.Combine(parent, CheckedName(name) + (folder ? "" : Path.GetExtension(path)));
            if (LocalTrackIndex.Paths.Equals(path, target)) return;
            if (File.Exists(target) || Directory.Exists(target)) throw new IOException("该名称已存在。");
            if (folder)
                RenameFolder(path, target);
            else
            {
                File.Move(path, target);
                if (_remembered.Remove(path)) _remembered.Add(target);
            }
            SaveState(); QueueScan();
            await ClearPreviewAsync();
        });
    }

    private Task RenameFoldersAsync(TrackFolder[] folders)
    {
        if (folders.Length == 1) return RenameAsync(folders[0].Path, true);
        var operations = new List<(string Path, string Name)>();
        foreach (var folder in folders.OrderByDescending(item => item.Path.Length))
        {
            var name = PromptName($"批量重命名（{operations.Count + 1}/{folders.Length}）", Path.GetFileName(folder.Path));
            if (name is null) return Task.CompletedTask;
            operations.Add((folder.Path, name));
        }
        return EditFoldersAsync("正在重命名…", operations.Select(operation => operation.Path).ToArray(), path =>
        {
            var name = CheckedName(operations.First(operation => LocalTrackIndex.Paths.Equals(operation.Path, path)).Name);
            var parent = Path.GetDirectoryName(path) ?? throw new IOException("驱动器根目录无法重命名。");
            var target = Path.Combine(parent, name);
            if (!LocalTrackIndex.Paths.Equals(path, target)) RenameFolder(path, target);
        });
    }

    private void RenameFolder(string path, string target)
    {
        LocalTrackOperations.RequireRealPath(path);
        Directory.Move(path, target);
        string? Remap(string? value) => value is null || !LocalTrackIndex.Contains(path, value) ? value
            : LocalTrackIndex.Paths.Equals(path, value) ? target : Path.Combine(target, Path.GetRelativePath(path, value));
        foreach (var original in _remembered.Where(p => LocalTrackIndex.Contains(path,p)).ToArray())
        {
            _remembered.Remove(original);
            _remembered.Add(Remap(original)!);
        }
        _state.Roots = _state.Roots.Select(value => Remap(value)!).ToList();
        _state.Expanded = _state.Expanded.Select(value => Remap(value)!).ToList();
        var renamedSelection = _selectedFolderPaths.Select(value => Remap(value)!).ToArray();
        _selectedFolderPaths.Clear();
        _selectedFolderPaths.UnionWith(renamedSelection);
        _folderAnchor = Remap(_folderAnchor);
        _state.Left = Remap(_state.Left);
        _state.Right = Remap(_state.Right);
    }

    private static string CheckedName(string name)
    {
        var reserved = name.Split('.')[0].ToUpperInvariant();
        if (name.Length == 0 || name is "." or ".." || name.EndsWith('.') ||
            name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            reserved is "CON" or "PRN" or "AUX" or "NUL" ||
            reserved.Length == 4 && (reserved.StartsWith("COM") || reserved.StartsWith("LPT")) && char.IsDigit(reserved[3]))
            throw new ArgumentException("文件名无效。");
        return name;
    }

    private string? PromptName(string title, string initial)
    {
        var name = new TextBox { Text = initial, Margin = new Thickness(10), MinWidth = 290 };
        var button = new Button { Content = "确定", IsDefault = true, Margin = new Thickness(10), HorizontalAlignment = HorizontalAlignment.Right };
        var panel = new StackPanel(); panel.Children.Add(name); panel.Children.Add(button);
        var window = Dialog(title, panel);
        window.Loaded += (_, _) => { name.Focus(); name.SelectAll(); };
        button.Click += (_, _) => window.DialogResult = true;
        return window.ShowDialog() == true ? name.Text.Trim() : null;
    }

    private Window Dialog(string title, UIElement content) => new()
    {
        Owner = Owner, Title = title, Content = content, WindowStartupLocation = WindowStartupLocation.CenterOwner,
        SizeToContent = SizeToContent.WidthAndHeight, ShowInTaskbar = false
    };

    private Task DeleteFoldersAsync(TrackFolder[] folders)
    {
        var paths = folders.Select(folder => folder.Path).ToArray();
        var roots = paths.Where(path => !paths.Any(other =>
            !LocalTrackIndex.Paths.Equals(other, path) && LocalTrackIndex.Contains(other, path))).ToArray();
        if (MessageBox.Show(Owner, $"将以下 {roots.Length} 个真实文件夹及其全部内容移到 Windows 回收站？\n" +
            string.Join("\n", roots),
            "删除真实文件夹", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            return Task.CompletedTask;
        return EditFoldersAsync("正在移到回收站…", roots, path =>
        {
            LocalTrackOperations.Recycle(path);
            _state.Roots.RemoveAll(root => LocalTrackIndex.Contains(path, root));
            _state.Expanded.RemoveAll(root => LocalTrackIndex.Contains(path, root));
            _selectedFolderPaths.RemoveWhere(root => LocalTrackIndex.Contains(path, root));
        });
    }

    private Task EditFoldersAsync(string status, string[] paths, Action<string> edit) =>
        RunAsync(status, async token =>
        {
            var errors = new List<string>();
            var done = 0;
            foreach (var path in paths)
            {
                if (token.IsCancellationRequested) break;
                try { edit(path); done++; }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or
                    ArgumentException or System.Runtime.InteropServices.COMException)
                { errors.Add($"{path}：{error.Message}"); }
                await System.Windows.Threading.Dispatcher.Yield();
            }
            SaveState(); QueueScan();
            await ClearPreviewAsync();
            ShowBatch($"成功 {done} 个，未处理 {paths.Length - done - errors.Count} 个。", errors);
        });

    private Task DeleteRowsAsync(TrackIndexRow[] rows)
    {
        if (MessageBox.Show(Owner, $"将选中的 {rows.Length} 个真实轨迹文件移到 Windows 回收站？",
            "删除轨迹文件", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            return Task.CompletedTask;
        return RunAsync("正在移到回收站…", async token =>
        {
            var errors = new List<string>();
            var deleted = 0;
            foreach (var row in rows)
            {
                if (token.IsCancellationRequested) break;
                try { LocalTrackOperations.Recycle(row.Path); deleted++; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
                { errors.Add($"{row.Path}：{ex.Message}"); }
                await System.Windows.Threading.Dispatcher.Yield();
            }
            QueueScan();
            await SetTrackVisibilityAsync(rows.Where(row => !File.Exists(row.Path)).ToArray(), false, fit: false);
            ShowBatch($"已移到回收站 {deleted} 个，未处理 {rows.Length - deleted - errors.Count} 个。", errors);
        });
    }

    private Task PickTransferAsync(TrackIndexRow[] rows, bool copy)
    {
        var folders = _snapshot.Folders.Where(folder => folder.Available &&
            _state.Roots.Any(root => LocalTrackIndex.Contains(root, folder.Path))).ToArray();
        var selected = PickItem(copy ? "复制到已挂载文件夹" : "移动到已挂载文件夹", folders, nameof(TrackFolder.DisplayPath));
        return selected is null ? Task.CompletedTask : TransferAsync(rows, selected.Path, copy);
    }

    private T? PickItem<T>(string title, T[] items, string displayProperty, T? initial = null) where T : class
    {
        var picker = new ComboBox { ItemsSource = items, DisplayMemberPath = displayProperty,
            MinWidth = 465, MaxWidth = 720, MaxDropDownHeight = 350, Margin = new Thickness(0, 0, 0, 8) };
        picker.SelectedItem = initial ?? items.FirstOrDefault();
        var panel = new StackPanel { Margin = new Thickness(10) };
        panel.Children.Add(picker);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        panel.Children.Add(buttons);
        var ok = new Button { Content = "确定", IsDefault = true, IsEnabled = picker.SelectedItem is not null,
            Padding = new Thickness(8, 2, 8, 2), Margin = new Thickness(0, 0, 6, 0) };
        var window = Dialog(title, panel);
        picker.SelectionChanged += (_, _) => ok.IsEnabled = picker.SelectedItem is not null;
        ok.Click += (_, _) => window.DialogResult = true;
        buttons.Children.Add(ok);
        buttons.Children.Add(new Button { Content = "取消", IsCancel = true, Padding = new Thickness(8, 2, 8, 2) });
        return window.ShowDialog() == true ? picker.SelectedItem as T : null;
    }

    private Task TransferAsync(TrackIndexRow[] rows, string target, bool copy)
    {
        var conflict = TrackConflict.Skip;
        if (rows.Any(row => !LocalTrackIndex.Paths.Equals(row.Folder, target) && File.Exists(Path.Combine(target, Path.GetFileName(row.Path)))))
        {
            var option = Choose("目标存在同名文件", "跳过", "自动重命名", "覆盖并保留原目标备份");
            if (option < 0) return Task.CompletedTask;
            conflict = (TrackConflict)option;
        }
        return RunAsync(copy ? "正在复制轨迹…" : "正在移动轨迹…", async token =>
        {
            var errors = new List<string>();
            int done = 0, skipped = 0;
            foreach (var row in rows)
            {
                if (token.IsCancellationRequested) break;
                try
                {
                    if (await LocalTrackOperations.TransferAsync(row.Path, target, copy, conflict, token)) done++;
                    else skipped++;
                }
                catch (OperationCanceledException) { break; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                { errors.Add($"{row.Path}：{ex.Message}"); }
            }
            QueueScan();
            if (!copy) await ClearPreviewAsync();
            ShowBatch($"成功 {done} 个，跳过 {skipped} 个，未处理 {rows.Length - done - skipped - errors.Count} 个。", errors);
        });
    }

    private int Choose(string title, params string[] options)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(10) };
        var window = Dialog(title, panel);
        var index = -1;
        foreach (var (option, i) in options.Select((option, i) => (option, i)))
            panel.Children.Add(Button(option, () => { index = i; window.Close(); return Task.CompletedTask; }));
        panel.Children.Add(Button("取消", () => { window.Close(); return Task.CompletedTask; }));
        window.ShowDialog();
        return index;
    }

    private Task OpenExplorerAsync(string path) => RunAsync("打开资源管理器…", _ =>
    {
        var start = new ProcessStartInfo("explorer.exe") { UseShellExecute = false };
        start.ArgumentList.Add(path);
        Process.Start(start)?.Dispose();
        SetStatus("已打开资源管理器。");
        return Task.CompletedTask;
    });

    private Task ImportAsync(TrackIndexRow[] rows, Guid? projectId) =>
        RunAsync("正在导入项目…", async token =>
        {
            var message = await _main.ImportLibraryTracksAsync(rows.Select(row => row.Path).ToArray(), projectId, token);
            SetStatus(message.Split('\n')[0]);
            MessageBox.Show(Owner, message, "轨迹导入结果");
        });

    private Task ExportImagesAsync(TrackIndexRow[] rows, string? testDirectory = null) => RunAsync("正在读取标注图片信息…", async token =>
    {
        var sources = new List<(string Name, TrackImportResult Result)>();
        var errors = new List<string>();
        foreach (var row in rows)
        {
            var result = await Task.Run(() => _main.LocalTrackFiles.ImportAsync(row.Path, cancellationToken: token), token);
            if (result.IsSuccess) sources.Add((row.Name, result));
            else errors.AddRange(result.Errors.Select(error => error.Message));
        }
        var changed = new HashSet<string>(LocalTrackIndex.Paths);
        try
        {
            await LocalTrackOperations.PromptImageExportAsync(sources, _ => rows[0].Folder, token: token,
                automationDirectory:testDirectory, automationReplace:testDirectory is not null,
                onReplaced: path => changed.Add(path));
        }
        finally
        {
            QueueScan();
            foreach (var row in rows) _previewCache.Remove(row.Path);
            if (changed.Count > 0) ApplyKmzReplacements(changed);
        }
        await RefreshMapTracksAsync([]);
        if (testDirectory is null) ShowBatch($"读取了 {sources.Count} 个轨迹文件的标注。", errors);
    });

    private void ApplyKmzReplacements(HashSet<string> changed)
    {
        var renamed = new Dictionary<string,string>(LocalTrackIndex.Paths);
        var files = _snapshot.Files.ToArray();
        for (var i=0; i<files.Length; i++)
        {
            var row=files[i];
            if (!changed.Contains(row.Path)) continue;
            var path=Path.ChangeExtension(row.Path,".kmz");
            var file=new FileInfo(path);
            if (!file.Exists) continue;
            renamed[row.Path]=path;
            _previewCache.Remove(path);
            var updated=new TrackIndexRow(path,file.Length,file.LastWriteTimeUtc.Ticks,row.Stats,null)
                { ShownOnMap=row.ShownOnMap };
            files[i]=updated;
            if (_remembered.Remove(row.Path)) _remembered.Add(path);
            if (_visibleTracks.Remove(row.Path)) _visibleTracks[path]=updated;
            _transientTracks=_transientTracks.Select(item=>LocalTrackIndex.Paths.Equals(item.Path,row.Path)?updated:item).ToArray();
            if (LocalTrackIndex.Paths.Equals(_pickedPath,row.Path)) _pickedPath=path;
        }
        _snapshot=_snapshot with { Files=files };
        UpdateLists(true,true,renamed);
    }
    private async Task DuplicateAsync(TrackIndexRow[] rows, bool compareAgainstAll)
    {
        var mode = Choose("检测重复轨迹", "文件完全相同", "线路高度相似");
        if (mode < 0) return;
        await RunAsync("正在检测重复轨迹…", async token =>
        {
            var matches = await Task.Run(() => FindDuplicatesAsync(rows,
                compareAgainstAll ? _snapshot.Files : rows, mode == 0, token), token);
            if (matches.Results.Count == 0)
            {
                ShowBatch(matches.Limited ? "候选比较达到任务预算，已检查范围内没有匹配。" : "没有找到匹配的轨迹。", matches.Errors);
                return;
            }
            var items = new ListBox { MinWidth = 680, MaxWidth = 980, MaxHeight = 450, ItemsSource = matches.Results,
                DisplayMemberPath = nameof(DuplicateMatch.Label) };
            var content = new DockPanel { Margin = new Thickness(10) };
            var summary = new TextBlock { Text = matches.Limited ? "比较达到任务预算，以下为已完成的结果。" : "单击结果可在地图上对比。相似线路可能有不同的标注和记录数据。" };
            DockPanel.SetDock(summary, Dock.Top); content.Children.Add(summary); content.Children.Add(items);
            var window = Dialog(mode == 0 ? "相同文件" : "相似线路", content);
            items.SelectionChanged += async (_, _) =>
            {
                if (items.SelectedItem is DuplicateMatch match) await PreviewAsync([match.Left, match.Right]);
            };
            window.Closed += async (_, _) => await ClearPreviewAsync();
            window.Show();
            ShowBatch($"找到 {matches.Results.Count} 个匹配。", matches.Errors);
        });
    }

    private sealed record DuplicateMatch(TrackIndexRow Left, TrackIndexRow Right, double? Score)
    {
        public string Label => $"{Left.Name} · {Left.Folder}\n{Right.Name} · {Right.Folder} · " +
            (Score.HasValue ? $"双向覆盖 {Score:P0}" : $"SHA-256 相同 · {Left.Size:0.00} MB");
    }

    private static async Task<(List<DuplicateMatch> Results, List<string> Errors, bool Limited)> FindDuplicatesAsync(
        TrackIndexRow[] selected, TrackIndexRow[] candidates, bool exact, CancellationToken token)
    {
        var matches = new List<DuplicateMatch>();
        var errors = new List<string>();
        var hashes = new Dictionary<string, string?>(LocalTrackIndex.Paths);
        var indexes = candidates.GroupBy(row => row.Bytes).ToDictionary(group => group.Key, group => group.ToArray());
        var distances = candidates.Where(row => row.Stats?.Distance is > 0).OrderBy(row => row.Stats!.Distance).ToArray();
        var selectedPaths = selected.Select(row => row.Path).ToHashSet(LocalTrackIndex.Paths);
        var comparisons = 0;
        foreach (var a in selected)
        {
            token.ThrowIfCancellationRequested();
            var eligible = exact ? indexes.GetValueOrDefault(a.Bytes) ?? []
                : a.Stats?.Distance is { } km ? NearbyLengths(distances, km) : [];
            foreach (var b in eligible)
            {
                token.ThrowIfCancellationRequested();
                if (LocalTrackIndex.Paths.Equals(a.Path, b.Path) ||
                    selectedPaths.Contains(b.Path) && LocalTrackIndex.Paths.Compare(a.Path, b.Path) > 0) continue;
                if (++comparisons > (exact ? 100_000 : 8_000) || matches.Count >= 1_000) return (matches, errors, true);
                if (exact)
                {
                    if (await ReadHash(a) is { } hash && hash == await ReadHash(b)) matches.Add(new(a, b, null));
                }
                else if (a.Stats is { } left && b.Stats is { } right)
                {
                    var score = LocalTrackOperations.Similarity(left, right);
                    if (score >= .9) matches.Add(new(a, b, score));
                }
            }
        }
        return (matches, errors, false);

        async Task<string?> ReadHash(TrackIndexRow row)
        {
            if (hashes.TryGetValue(row.Path, out var cached)) return cached;
            try { return hashes[row.Path] = await LocalTrackOperations.HashAsync(row.Path, token); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { errors.Add($"{row.Path}：{ex.Message}"); return hashes[row.Path] = null; }
        }
    }

    private static IEnumerable<TrackIndexRow> NearbyLengths(TrackIndexRow[] rows, double km)
    {
        var low = 0;
        var high = rows.Length;
        while (low < high)
        {
            var middle = (low + high) / 2;
            if (rows[middle].Stats!.Distance < km * .9) low = middle + 1;
            else high = middle;
        }
        for (var i = low; i < rows.Length && rows[i].Stats!.Distance <= km / .9; i++)
            yield return rows[i];
    }

    private void ShowBatch(string text, List<string> errors)
    {
        SetStatus(text, errors);
        if (errors.Count > 0) MessageBox.Show(Owner, text + "\n" + string.Join("\n", errors.Take(30)),
            "操作结果", MessageBoxButton.OK, MessageBoxImage.Warning);
    }
}
