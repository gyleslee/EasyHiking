using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using HikingGuide.Application.Maps;
using HikingGuide.Infrastructure.Maps.Themes;
using HikingGuide.Infrastructure.Maps.Mapsforge;
using HikingGuide.Infrastructure.Projects;

namespace HikingGuide.App;

internal sealed class UnifiedMapWindow : Window
{
    private readonly App app = (App)System.Windows.Application.Current;
    private readonly IGlobalSettingsService settings;
    private readonly ListBox combinations = new() { SelectionMode = SelectionMode.Extended };
    private readonly ListBox members = new() { SelectionMode = SelectionMode.Extended, AllowDrop = true };
    private readonly ListBox files = new() { SelectionMode = SelectionMode.Extended };
    private readonly ComboBox formats = new();
    private ListBoxItem? renameRow;
    private TextBox? renameEditor;
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap };
    private readonly CheckBox enabled = new() { Content = "启用" };
    private readonly TextBox opacity = new() { Width = 54 };
    private readonly ComboBox role = new();
    private readonly ComboBox themes = new() { Width = 180 };
    private readonly ComboBox modes = new() { Width = 150 };
    private readonly TextBox categories = new()
    {
        Width = 190,
        ToolTip = "留空显示全部。可用逗号分隔多个类别，例如「道路，徒步路线，水源」，也可填写 MVT 图层名。"
    };
    private readonly StackPanel modeField;
    private readonly StackPanel categoryField;
    private readonly Button applyMemberButton;
    private readonly UnifiedMaps.Inventory inventory;
    private readonly Dictionary<Guid, UnifiedMapFile> library;
    private readonly List<UnifiedMapCombination> drafts;
    private UnifiedMapCombination? draft;
    private bool sweepingSelection;
    private bool refreshingMemberRows;
    private (string Opacity, string? Mode) shownMemberValues;
    private readonly string boundsPath = Path.Combine(new ApplicationDataPaths().RootDirectory,"unified-map-window.json");

    public UnifiedMapWindow(IGlobalSettingsService settings, UnifiedMapFormat sourceFormat)
    {
        this.settings = settings;
        inventory = app.MapRegistry.Read();
        var online = UnifiedMaps.OnlineSources(settings.Current);
        library = inventory.Files.Values.Concat(settings.Current.MapSources.Where(source => !source.IsLocalCollection)
            .Select(source => new UnifiedMapFile(source.Id, source.Name, "", UnifiedMapFormat.Online,
                online.ContainsKey(source.Id), false, source.MinZoom, source.MaxZoom, source.Attribution)))
            .ToDictionary(file => file.Id);
        drafts = inventory.State.Combinations.ToList();
        Title = "地图组合管理";
        Width = 1200; Height = 700; MinWidth = 800; MinHeight = 510;
        ResizeMode = ResizeMode.CanResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        RestorePlacement();
        Closed += (_,_) => SavePlacement();

        var layout = new Grid { Margin = new(12) };
        foreach (double width in new[] { 0.9, 1.22, 1.6 })
            layout.ColumnDefinitions.Add(new() { Width = new(width,GridUnitType.Star) });
        layout.RowDefinitions.Add(new() { Height = new(1,GridUnitType.Star) });
        layout.RowDefinitions.Add(new() { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new() { Height = GridLength.Auto });
        Content = layout;

        combinations.SelectionChanged += (_,_) => { if (!sweepingSelection) ChooseCombination(); };
        BindSelectionDrag(combinations, ChooseCombination);
        ActionItem[] combinationActions =
        [
            new("新建", New),
            new("复制", Copy, () => SelectedCombination is not null),
            new("重命名", Rename, HasEditableCombinationSelection),
            new("删除", Delete, HasEditableCombinationSelection),
            new("详情", Details, () => SelectedCombination is not null),
            new("覆盖范围", Coverage, () => combinations.SelectedItems.Count == 1)
        ];
        AddPane(layout, 0, "地图组合", combinations, combinationActions);
        Closing += (_, _) => FinishRename();

        members.DisplayMemberPath = nameof(Choice.Label);
        members.SelectionChanged += (_, _) => { if (!refreshingMemberRows && !sweepingSelection) ShowMember(); };
        BindSelectionDrag(members, ShowMember, () =>
        {
            var selected = SelectedMemberIds();
            if (selected.Count > 0)
                DragDrop.DoDragDrop(members, new DataObject("EasyHikingMember", string.Join(";", selected)), DragDropEffects.Move);
        });
        members.DragOver += (_,e) =>
        {
            e.Effects = e.Data.GetDataPresent("EasyHikingFiles") ? DragDropEffects.Copy :
                e.Data.GetDataPresent("EasyHikingMember") ? DragDropEffects.Move : DragDropEffects.None;
            e.Handled=true;
        };
        members.Drop += (_,e) =>
        {
            if (e.Data.GetData("EasyHikingFiles") is string ids)
                Add(ids.Split(';').Select(Guid.Parse));
            else if (e.Data.GetData("EasyHikingMember") is string id && draft is not null)
            {
                int index = Array.FindIndex(draft.Members,member=>member.Id==ItemAt(members,e.OriginalSource)?.Id);
                MoveMembers(id.Split(';').Select(Guid.Parse).ToHashSet(), index);
            }
        };
        bool CanMoveUp() => CanMoveMembers(up: true);
        bool CanMoveDown() => CanMoveMembers(up: false);
        bool HasMember() => SelectedMember() is not null;
        ActionItem applyMember = new("应用成员设置", ApplyMember, HasMember);
        AddPane(layout, 1, "成员顺序（上方压在下方）", members,
        [
            new("置顶", () => MoveMembers(SelectedMemberIds(), 0), CanMoveUp),
            new("上移", () => StepMembers(up: true), CanMoveUp),
            new("下移", () => StepMembers(up: false), CanMoveDown),
            new("置底", () => MoveMembers(SelectedMemberIds(), -1), CanMoveDown),
            new("设置透明度…", SetMemberOpacity, HasMember),
            new("移除", Remove, HasMember)
        ], extraMenuAction: applyMember);

        formats.ItemsSource = new[] { "全部", "GOL", "MAP", "PMTiles", "MBTiles", "XYZ", "在线图源" };
        formats.SelectedIndex = (int)sourceFormat+1;
        formats.SelectionChanged += (_,_) => ListFiles();
        files.DisplayMemberPath = nameof(UnifiedMapFile.Display);
        files.MouseDoubleClick += (_,_) => AddSelected();
        BindSelectionDrag(files, oldDrag: () =>
        {
            if (files.SelectedItems.Count==0) return;
            var ids = string.Join(";",files.SelectedItems.OfType<UnifiedMapFile>().Select(file=>file.Id));
            DragDrop.DoDragDrop(files,new DataObject("EasyHikingFiles",ids),DragDropEffects.Copy);
        });
        AddPane(layout, 2, "地图来源", files,
            [new("添加所选", AddSelected, () => draft is not null && files.SelectedItems.Count > 0)], formats);

        role.ItemsSource=new[]{"基础地图","区域补充","专题叠加"};
        themes.DisplayMemberPath=nameof(ThemeChoice.Label);
        themes.ItemsSource = new[]{ new ThemeChoice(null,"继承组合或单图主题") }
            .Concat(app.VectorThemes.Themes.Select(item=>new ThemeChoice(item.Id,item.Name))).ToArray();
        modes.DisplayMemberPath=nameof(ThemeChoice.Label);
        var editor = new WrapPanel { Margin = new(0,8,0,8) };
        editor.Children.Add(enabled);
        Labeled(editor,"不透明度 %",opacity); Labeled(editor,"用途",role); Labeled(editor,"主题",themes);
        modeField = Labeled(editor, "模式", modes);
        categoryField = Labeled(editor, "类别筛选", categories);
        modeField.Visibility = categoryField.Visibility = Visibility.Collapsed;
        System.Windows.Automation.AutomationProperties.SetName(categories, "类别筛选");
        themes.SelectionChanged += (_, _) => ShowModes(null);
        applyMemberButton = CreateButton(applyMember, new Thickness(6, 0, 0, 0));
        applyMemberButton.IsEnabled = false;
        editor.Children.Add(applyMemberButton);
        foreach (var control in new Control[] { enabled, opacity, role, themes, modes, categories })
        {
            control.VerticalAlignment = VerticalAlignment.Center;
            control.VerticalContentAlignment = VerticalAlignment.Center;
            if (control is ComboBox) control.Padding = new Thickness(5, 0, 5, 0);
        }
        Grid.SetRow(editor,1); Grid.SetColumnSpan(editor,3); layout.Children.Add(editor);
        var footer = new DockPanel();
        var commands = Buttons(new ActionItem("关闭", Close));
        DockPanel.SetDock(commands,Dock.Right);
        footer.Children.Add(commands); footer.Children.Add(status);
        Grid.SetRow(footer,2); Grid.SetColumnSpan(footer,3); layout.Children.Add(footer);
        ListCombinations();
        ListFiles();
    }

    private sealed record Choice(Guid Id,string Label,bool Legacy=false);
    private sealed record ThemeChoice(string? Id,string Label);
    private static Choice? ItemAt(ListBox box, object original) => original is DependencyObject item
        ? (ItemsControl.ContainerFromElement(box,item) as ListBoxItem)?.DataContext as Choice : null;
    private void BindSelectionDrag(ListBox list, Action? selectionCompleted = null, Action? oldDrag = null)
    {
        var start = -1;
        var previous = -1;
        var origin = new Point();
        object[] retained = [];
        var alternateDrag = false;
        list.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (e.OriginalSource is not Visual source ||
                renameEditor is not null && (ReferenceEquals(source, renameEditor) || source.IsDescendantOf(renameEditor)) ||
                ItemsControl.ContainerFromElement(list, source) is not ListBoxItem row) return;
            start = list.ItemContainerGenerator.IndexFromContainer(row);
            origin = e.GetPosition(list);
            retained = Keyboard.Modifiers.HasFlag(ModifierKeys.Control) ? list.SelectedItems.Cast<object>().ToArray() : [];
            alternateDrag = oldDrag is not null && Keyboard.Modifiers.HasFlag(ModifierKeys.Alt);
            if (alternateDrag)
            {
                if (!row.IsSelected) list.SelectedIndex = start;
                e.Handled = true;
            }
        };
        list.PreviewMouseMove += (_, e) =>
        {
            if (start < 0 || e.LeftButton != MouseButtonState.Pressed) return;
            var point = e.GetPosition(list);
            if (previous < 0 && Math.Abs(point.Y - origin.Y) < SystemParameters.MinimumVerticalDragDistance &&
                Math.Abs(point.X - origin.X) < SystemParameters.MinimumHorizontalDragDistance) return;
            if (alternateDrag) { start = -1; oldDrag!(); return; }
            var scroll = FavoritesPanel.Descendants<ScrollViewer>(list).FirstOrDefault();
            if (point.Y < 8) scroll?.LineUp();
            else if (point.Y > list.ActualHeight - 20) scroll?.LineDown();
            var position = new Point(origin.X, Math.Clamp(point.Y, 0, Math.Max(0, list.ActualHeight - 20)));
            if (list.InputHitTest(position) is not DependencyObject hit ||
                ItemsControl.ContainerFromElement(list, hit) is not ListBoxItem row)
                return;
            var end = list.ItemContainerGenerator.IndexFromContainer(row);
            if (end < 0 || end == previous) return;
            if (previous < 0 && !list.CaptureMouse()) return;
            previous = end;
            sweepingSelection = true;
            SelectRange(list, start, end, retained);
            e.Handled = true;
        };
        list.PreviewMouseLeftButtonUp += (_, e) =>
        {
            if (previous >= 0) e.Handled = true;
            Finish();
            if (list.IsMouseCaptured) list.ReleaseMouseCapture();
        };
        list.LostMouseCapture += (_, e) => { if (ReferenceEquals(e.OriginalSource, list)) Finish(); };

        void Finish()
        {
            var dragged = previous >= 0;
            start = previous = -1;
            sweepingSelection = false;
            if (dragged) selectionCompleted?.Invoke();
        }
    }

    internal static void SelectRange(ListBox list, int start, int end, IEnumerable<object> retained)
    {
        var first = Math.Min(start, end);
        var last = Math.Max(start, end);
        list.SelectedItems.Clear();
        foreach (var item in Enumerable.Range(first, last - first + 1).Select(i => list.Items[i]).Concat(retained).Distinct())
            list.SelectedItems.Add(item);
    }

    private sealed record ActionItem(string Text, Action Click, Func<bool>? CanExecute = null);
    private Choice? SelectedCombination => (combinations.SelectedItem as ListBoxItem)?.Tag as Choice;
    private Choice[] SelectedCombinations() => combinations.SelectedItems.OfType<ListBoxItem>().Select(row => (Choice)row.Tag).ToArray();
    private bool HasEditableCombinationSelection() => SelectedCombinations() is { Length: > 0 } items && items.All(item => !item.Legacy);

    private static WrapPanel Buttons(params ActionItem[] actions)
    {
        var group = new WrapPanel { Margin = new(0,5,0,0) };
        foreach (var action in actions) group.Children.Add(CreateButton(action, new Thickness(0, 0, 5, 3)));
        return group;
    }

    private static Button CreateButton(ActionItem action, Thickness margin)
    {
        var button = new Button
        {
            Content = action.Text, Padding = new(8, 4, 8, 4), Margin = margin,
            VerticalAlignment = VerticalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center
        };
        button.Click += (_, _) => action.Click();
        return button;
    }

    private static void AddListMenu(ListBox list, IEnumerable<ActionItem> actions)
    {
        var menu = new ContextMenu();
        foreach (var action in actions)
        {
            var entry = new MenuItem { Header = action.Text };
            entry.Click += (_, _) => action.Click();
            menu.Opened += (_, _) => entry.IsEnabled = action.CanExecute?.Invoke() ?? true;
            menu.Items.Add(entry);
        }
        list.ContextMenu = menu;
        list.PreviewMouseRightButtonDown += (_, e) =>
        {
            if (e.OriginalSource is DependencyObject source &&
                ItemsControl.ContainerFromElement(list, source) is ListBoxItem { IsSelected: false } row)
                list.SelectedIndex = list.ItemContainerGenerator.IndexFromContainer(row);
        };
    }
    private static StackPanel Labeled(Panel parent,string label,Control child)
    {
        var field = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        field.Children.Add(new TextBlock
        {
            Text = label, VerticalAlignment = VerticalAlignment.Center, Margin = new(12, 0, 5, 0)
        });
        field.Children.Add(child);
        parent.Children.Add(field);
        return field;
    }
    private static void AddPane(Grid grid, int column, string title, ListBox list, ActionItem[] actions,
        Control? selector = null, ActionItem? extraMenuAction = null)
    {
        var content=new DockPanel { Margin=new(6) };
        if (selector is not null)
        {
            DockPanel.SetDock(selector, Dock.Top);
            content.Children.Add(selector);
        }
        var commands = Buttons(actions);
        AddListMenu(list, extraMenuAction is null ? actions : [.. actions, extraMenuAction]);
        DockPanel.SetDock(commands,Dock.Bottom); content.Children.Add(commands);
        content.Children.Add(list);
        var group=new GroupBox { Header=title,Content=content,Margin=new(0,0,7,0) };
        Grid.SetColumn(group,column); grid.Children.Add(group);
    }
    private void ListCombinations(Guid? select=null)
    {
        select ??= SelectedCombination?.Id;
        var items = drafts.Select(item => new Choice(item.Id, item.Name))
            .Concat(inventory.Legacy.Select(item => new Choice(item.Id, item.Display, true)))
            .Select(choice => new ListBoxItem
            {
                Content = choice.Label, Tag = choice, HorizontalContentAlignment = HorizontalAlignment.Stretch
            }).ToArray();
        combinations.ItemsSource = items;
        combinations.SelectedItem = items.FirstOrDefault(row => ((Choice)row.Tag).Id == select) ?? items.FirstOrDefault();
    }
    private void ListFiles() => files.ItemsSource = library.Values
        .Where(item => (item.Format != UnifiedMapFormat.Online || item.Available) &&
            (formats.SelectedIndex <= 0 || (int)item.Format == formats.SelectedIndex - 1))
        .OrderBy(item => item.Name).ToArray();
    private void ChooseCombination()
    {
        FinishRename();
        var item = SelectedCombination;
        draft = drafts.FirstOrDefault(combo => combo.Id == item?.Id);
        ListMembers();
        if(item?.Legacy==true) status.Text="旧版组合由原读取器继续处理。复制后逐成员显示，原组合的专用重叠、字段映射仍保留在原组合。";
    }
    private void ListMembers(Guid? select = null, bool preserveEditor = false, IReadOnlySet<Guid>? selection = null)
    {
        var ids = draft?.Members.Select(member => new Choice(member.Id,
            $"不透明度 {OpacityText(member.Opacity)}%  ·  " +
            (member.Enabled ? "" : "已停用  ·  ") +
            (library.GetValueOrDefault(member.FileId)?.Display ??
                (member.Online ? "已移除的在线图源 " : "已移除的地图 ") + member.FileId.ToString("N")[..8]))).ToArray()
            ?? inventory.Legacy.FirstOrDefault(item=>item.Id==SelectedCombination?.Id)?.FileIds.Select(id=>new Choice(id,inventory.Files.GetValueOrDefault(id)?.Display??"地图已丢失")).ToArray()
            ?? [];
        refreshingMemberRows = true;
        try
        {
            members.ItemsSource = ids;
            members.SelectedItem = ids.FirstOrDefault(item => item.Id == select) ?? ids.FirstOrDefault();
            if (selection is not null)
            {
                members.SelectedItems.Clear();
                foreach (var item in ids.Where(item => selection.Contains(item.Id))) members.SelectedItems.Add(item);
            }
        }
        finally { refreshingMemberRows = false; }
        if (!preserveEditor) ShowMember();
    }
    private bool Replace(UnifiedMapCombination value)
    {
        if (!Persist(value.Id, value)) return false;
        drafts[drafts.FindIndex(item=>item.Id==value.Id)]=value;
        draft=value;
        return true;
    }

    private void FinishRename(bool save = true)
    {
        if (renameRow is not { Tag: Choice choice } row || renameEditor is not { } editor) return;
        renameRow = null;
        renameEditor = null;
        var value = editor.Text.Trim();
        if (save && value != choice.Label)
        {
            if (value.Length == 0) status.Text = "地图组合名称不能为空。";
            else
            {
                int index = drafts.FindIndex(item => item.Id == choice.Id);
                var changed = drafts[index] with { Name = value };
                if (Persist(changed.Id, changed))
                {
                    drafts[index] = changed;
                    if (draft?.Id == changed.Id) draft = changed;
                    choice = choice with { Label = value };
                    row.Tag = choice;
                }
            }
        }
        row.Content = choice.Label;
    }

    private void New()
    {
        var item=new UnifiedMapCombination(Guid.NewGuid(),"新地图组合",[]);
        if (!Persist(item.Id, item)) return;
        drafts.Add(item); ListCombinations(item.Id); Rename();
    }
    private void Copy()
    {
        var copies = SelectedCombinations().Select(item =>
        {
            var original = drafts.FirstOrDefault(value => value.Id == item.Id);
            var legacy = inventory.Legacy.FirstOrDefault(value => value.Id == item.Id);
            var source = original?.Members ?? legacy?.Members.DistinctBy(member => member.FileId).ToArray() ?? [];
            return new UnifiedMapCombination(Guid.NewGuid(), (original?.Name ?? legacy?.Name ?? item.Label) + " 副本",
                source.Select(member => member with { Id = Guid.NewGuid() }).ToArray());
        }).ToArray();
        if (copies.Length == 0 || !Persist(copies.ToDictionary(item => item.Id, item => (UnifiedMapCombination?)item))) return;
        drafts.AddRange(copies);
        ListCombinations(copies[0].Id);
    }
    private void Rename()
    {
        if (!HasEditableCombinationSelection()) return;
        var selected = SelectedCombinations();
        if (selected.Length > 1)
        {
            var changes = new Dictionary<Guid, UnifiedMapCombination?>();
            foreach (var item in selected)
            {
                var value = FavoritesDialogs.Prompt(this, $"重命名地图组合（{changes.Count + 1}/{selected.Length}）",
                    item.Label, item.Label)?.Trim();
                if (string.IsNullOrEmpty(value)) return;
                changes.Add(item.Id, drafts.First(combo => combo.Id == item.Id) with { Name = value });
            }
            if (!Persist(changes)) return;
            for (var i = 0; i < drafts.Count; i++)
                if (changes.TryGetValue(drafts[i].Id, out var change)) drafts[i] = change!;
            ListCombinations(selected[0].Id);
            return;
        }
        if (draft is null || combinations.SelectedItem is not ListBoxItem row) return;
        if (renameRow == row) return;
        FinishRename();
        var editor = new TextBox { Text = draft.Name, VerticalContentAlignment = VerticalAlignment.Center };
        System.Windows.Automation.AutomationProperties.SetName(editor, "地图组合名称");
        editor.LostKeyboardFocus += (_, _) => { if (renameEditor == editor) FinishRename(); };
        editor.KeyDown += (_, e) =>
        {
            if (e.Key is not (Key.Enter or Key.Escape)) return;
            FinishRename(save: e.Key == Key.Enter);
            row.Focus();
            e.Handled = true;
        };
        renameRow = row;
        renameEditor = editor;
        row.Content = editor;
        combinations.ScrollIntoView(row);
        combinations.UpdateLayout();
        editor.Focus();
        editor.SelectAll();
    }
    private void Delete()
    {
        if (!HasEditableCombinationSelection()) return;
        var selected = SelectedCombinations();
        if (MessageBox.Show(this, $"从图源库删除以下 {selected.Length} 个组合？\n{string.Join("\n", selected.Select(item => item.Label))}", "删除地图组合",
            MessageBoxButton.YesNo,MessageBoxImage.Question,MessageBoxResult.No)!=MessageBoxResult.Yes)return;
        var changes = selected.ToDictionary(item => item.Id, _ => (UnifiedMapCombination?)null);
        if (Persist(changes)) { drafts.RemoveAll(item => changes.ContainsKey(item.Id)); ListCombinations(); }
    }
    private void Details()
    {
        if (combinations.SelectedItems.Count > 1)
        {
            status.Text = string.Join("；", SelectedCombinations().Select(item =>
                $"{item.Label} · {drafts.FirstOrDefault(value => value.Id == item.Id)?.Members.Length ??
                    inventory.Legacy.FirstOrDefault(value => value.Id == item.Id)?.Members.Length ?? 0} 个成员"));
            return;
        }
        if(draft is not null)status.Text=$"{draft.Name} · {draft.Members.Length} 个成员 · {draft.Id}";
        else if(SelectedCombination is { } choice)status.Text=choice.Label+" · "+choice.Id;
    }
    private void Coverage()
    {
        var catalog=new MapsforgeCatalog(new ApplicationDataPaths().RootDirectory).Read();
        if (combinations.SelectedItems.Count != 1 || SelectedCombination is not { } selected) return;
        var item=catalog.Combinations.FirstOrDefault(combo=>combo.Id==selected.Id);
        if(item is null && draft is not null)
        {
            var members=draft.Members.Where(member=>inventory.Files.GetValueOrDefault(member.FileId)?.Format==UnifiedMapFormat.Map)
                .Select((member,index)=>new MapsforgeMember(member.FileId,"",member.Enabled,-index,MapsforgePurpose.BaseMap,[])).ToArray();
            item=members.Length==0?null:new(draft.Id,draft.Name,MapsforgeOverlap.StackAll,members);
        }
        if(item is null){status.Text="当前组合没有 MAP 成员覆盖范围。";return;}
        MapsforgePanel.ShowCoverage(this,item,catalog.Files);
    }
    private void AddSelected()=>Add(files.SelectedItems.OfType<UnifiedMapFile>().Select(file=>file.Id));
    private void Add(IEnumerable<Guid> values)
    {
        if(draft is null){status.Text="请先新建或选择统一组合。";return;}
        var used=draft.Members.Select(member=>member.FileId).ToHashSet();
        var additions = values.Select(id => library.GetValueOrDefault(id)).OfType<UnifiedMapFile>()
            .Where(file => (file.Format != UnifiedMapFormat.Online || file.Available) && used.Add(file.Id))
            .Select(file => new UnifiedMapMember(Guid.NewGuid(), file.Id, Online: file.Format == UnifiedMapFormat.Online)).ToArray();
        if(additions.Length==0)return;
        if (Replace(draft with{Members=[..additions,..draft.Members]}))
            ListMembers(selection: additions.Select(item => item.Id).ToHashSet());
    }
    private void Remove()
    {
        var selected = SelectedMemberIds();
        if (draft is null || selected.Count == 0) return;
        if (Replace(draft with { Members = draft.Members.Where(member => !selected.Contains(member.Id)).ToArray() })) ListMembers();
    }

    private HashSet<Guid> SelectedMemberIds() => members.SelectedItems.OfType<Choice>().Select(item => item.Id).ToHashSet();

    private bool CanMoveMembers(bool up)
    {
        if (draft is null) return false;
        var selected = SelectedMemberIds();
        var ordered = draft.Members;
        for (var i = 1; i < ordered.Length; i++)
            if (selected.Contains(ordered[i].Id) != selected.Contains(ordered[i - 1].Id) &&
                selected.Contains(ordered[i].Id) == up) return true;
        return false;
    }

    private void StepMembers(bool up)
    {
        if (draft is null || !CanMoveMembers(up)) return;
        var selected = SelectedMemberIds();
        var ordered = draft.Members.ToArray();
        for (var i = 1; i < ordered.Length; i++)
        {
            var from = up ? i : ordered.Length - 1 - i;
            var to = up ? from - 1 : from + 1;
            if (selected.Contains(ordered[from].Id) && !selected.Contains(ordered[to].Id))
                (ordered[from], ordered[to]) = (ordered[to], ordered[from]);
        }
        if (Replace(draft with { Members = ordered })) ListMembers(selection: selected);
    }

    private void MoveMembers(IReadOnlySet<Guid> selected, int index)
    {
        if (draft is null || selected.Count == 0) return;
        var original = draft.Members;
        var remaining = original.Where(item => !selected.Contains(item.Id)).ToList();
        var insert = index < 0 ? remaining.Count : original.Take(index)
            .Count(item => !selected.Contains(item.Id));
        remaining.InsertRange(insert, original.Where(item => selected.Contains(item.Id)));
        if (Replace(draft with { Members = remaining.ToArray() })) ListMembers(selection: selected);
    }
    private UnifiedMapMember? SelectedMember() => draft?.Members.FirstOrDefault(member=>member.Id==(members.SelectedItem as Choice)?.Id);
    private void ShowMember()
    {
        var member=SelectedMember();
        bool vector=member is not null && inventory.Files.GetValueOrDefault(member.FileId)?.Vector==true;
        enabled.IsEnabled = opacity.IsEnabled = role.IsEnabled = applyMemberButton.IsEnabled = member is not null;
        themes.IsEnabled = categories.IsEnabled = vector;
        categoryField.Visibility = vector ? Visibility.Visible : Visibility.Collapsed;
        enabled.IsChecked=member?.Enabled??false;
        opacity.Text = OpacityText(member?.Opacity ?? 1);
        role.SelectedIndex=(int)(member?.Role??UnifiedMapRole.BaseMap);
        themes.SelectedItem=themes.Items.OfType<ThemeChoice>().FirstOrDefault(item=>item.Id==member?.ThemeId);
        ShowModes(member?.Mode);
        categories.Text=string.Join("，",member?.Categories??[]);
        shownMemberValues = (opacity.Text, (modes.SelectedItem as ThemeChoice)?.Id);
        applyMemberButton.ToolTip = members.SelectedItems.Count > 1 ? "将本次修改的项目应用到所选成员。" : null;
    }
    private void ShowModes(string? selected)
    {
        var theme=app.VectorThemes.Themes.FirstOrDefault(item=>item.Id==(themes.SelectedItem as ThemeChoice)?.Id);
        var items=theme?.Modes.Select(mode=>new ThemeChoice(mode.Id,mode.Label("en"))).ToArray()??[];
        modes.ItemsSource = items;
        modes.SelectedItem = items.FirstOrDefault(mode => mode.Id == (selected ?? theme?.DefaultMode)) ?? items.FirstOrDefault();
        modeField.Visibility = themes.IsEnabled && items.Length > 1 ? Visibility.Visible : Visibility.Collapsed;
    }
    private static string OpacityText(double value) => (value * 100).ToString("0.##", CultureInfo.CurrentCulture);

    private bool TryReadOpacity(string text, out double percentage)
    {
        if (double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out percentage) &&
            double.IsFinite(percentage) && percentage is >= 0 and <= 100) return true;
        status.Text = "不透明度须在 0–100 之间。";
        return false;
    }

    private void SetMemberOpacity()
    {
        if (SelectedMember() is not { } member) return;
        var ids = SelectedMemberIds();
        var mapName = ids.Count == 1 ? library.GetValueOrDefault(member.FileId)?.Name ?? "当前成员地图"
            : $"所选的 {ids.Count} 个成员";
        var input = FavoritesDialogs.Prompt(this, "设置透明度",
            $"{mapName}\n不透明度（%）    0 完全透明，100 完全不透明", OpacityText(member.Opacity));
        if (input is null || !TryReadOpacity(input, out var percentage)) return;
        var change = member with { Opacity = percentage / 100 };
        if (SaveMembers(value => value with { Opacity = change.Opacity }, ids, preserveEditor: true))
            shownMemberValues.Opacity = opacity.Text = OpacityText(change.Opacity);
    }

    private void ApplyMember()
    {
        if (SelectedMember() is not { } member || !TryReadOpacity(opacity.Text, out var percentage)) return;
        var selected = SelectedMemberIds();
        var newRole = (UnifiedMapRole)Math.Max(0, role.SelectedIndex);
        var theme = (themes.SelectedItem as ThemeChoice)?.Id;
        var mode = (modes.SelectedItem as ThemeChoice)?.Id;
        var filter = categories.Text.Split([',', '，'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        bool ApplyField(bool changed) => selected.Count == 1 || changed;
        SaveMembers(value =>
        {
            var vector = inventory.Files.GetValueOrDefault(value.FileId)?.Vector == true;
            return value with
            {
                Enabled = ApplyField(member.Enabled != (enabled.IsChecked == true)) ? enabled.IsChecked == true : value.Enabled,
                Opacity = ApplyField(OpacityText(percentage / 100) != shownMemberValues.Opacity) ? percentage / 100 : value.Opacity,
                Role = ApplyField(member.Role != newRole) ? newRole : value.Role,
                ThemeId = vector && themes.IsEnabled && ApplyField(theme != member.ThemeId) ? theme : value.ThemeId,
                Mode = vector && themes.IsEnabled && ApplyField(theme != member.ThemeId || mode != shownMemberValues.Mode) ? mode : value.Mode,
                Categories = vector && categories.IsEnabled && ApplyField(!filter.SequenceEqual(member.Categories ?? [])) ? filter : value.Categories
            };
        }, selected);
    }

    private bool SaveMembers(Func<UnifiedMapMember, UnifiedMapMember> update, IReadOnlySet<Guid> ids, bool preserveEditor = false)
    {
        if (draft is null || !Replace(draft with
            { Members = draft.Members.Select(value => ids.Contains(value.Id) ? update(value) : value).ToArray() })) return false;
        ListMembers(preserveEditor: preserveEditor, selection: ids);
        return true;
    }
    private bool Persist(Guid id, UnifiedMapCombination? replacement)
        => Persist(new Dictionary<Guid, UnifiedMapCombination?> { [id] = replacement });

    private bool Persist(IReadOnlyDictionary<Guid, UnifiedMapCombination?> changes)
    {
        try
        {
            var state = app.MapRegistry.Read().State;
            var combinations = state.Combinations.ToList();
            foreach (var (id, replacement) in changes)
            {
                var index = combinations.FindIndex(item => item.Id == id);
                if (replacement is null)
                {
                    if (index >= 0) combinations.RemoveAt(index);
                }
                else if (index >= 0) combinations[index] = replacement;
                else combinations.Add(replacement);
            }
            app.MapRegistry.Save(state with { Combinations = combinations.ToArray() });
            _ = app.RefreshMapRegistryAsync(settings);
            status.Text = "已自动保存。";
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        { status.Text = "保存失败。" + error.Message; return false; }
    }
    private sealed record Placement(double Left,double Top,double Width,double Height,bool Maximized);
    private void RestorePlacement()
    {
        try
        {
            if (!File.Exists(boundsPath) || System.Text.Json.JsonSerializer.Deserialize<Placement>(File.ReadAllText(boundsPath)) is not {} value) return;
            Width=Math.Max(MinWidth,value.Width);Height=Math.Max(MinHeight,value.Height);
            var screen=new Rect(SystemParameters.VirtualScreenLeft,SystemParameters.VirtualScreenTop,SystemParameters.VirtualScreenWidth,SystemParameters.VirtualScreenHeight);
            if(screen.Contains(new Point(value.Left,value.Top)))
            {WindowStartupLocation=WindowStartupLocation.Manual;Left=value.Left;Top=value.Top;}
            if(value.Maximized)WindowState=WindowState.Maximized;
        }
        catch(Exception error)when(error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException){}
    }
    private void SavePlacement()
    {
        var rect=RestoreBounds;
        try { File.WriteAllText(boundsPath,System.Text.Json.JsonSerializer.Serialize(new Placement(rect.Left,rect.Top,rect.Width,rect.Height,WindowState==WindowState.Maximized))); }
        catch(Exception error)when(error is IOException or UnauthorizedAccessException or ArgumentException){}
    }
}
