using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using HikingGuide.Application.Maps;
using HikingGuide.Infrastructure.Maps.Themes;
using HikingGuide.Infrastructure.Maps.Mapsforge;
using HikingGuide.Infrastructure.Projects;

namespace HikingGuide.App;

internal sealed class UnifiedMapWindow : Window
{
    private readonly App app = (App)System.Windows.Application.Current;
    private readonly IGlobalSettingsService settings;
    private readonly ListBox combinations = new();
    private readonly ListBox members = new() { AllowDrop = true };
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
    private Guid? dragged;
    private Point press;
    private bool refreshingMemberRows;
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

        combinations.SelectionChanged += (_,_) => ChooseCombination();
        ActionItem[] combinationActions =
        [
            new("新建", New),
            new("复制", Copy, () => SelectedCombination is not null),
            new("重命名", Rename, () => draft is not null),
            new("删除", Delete, () => draft is not null),
            new("详情", Details, () => SelectedCombination is not null),
            new("覆盖范围", Coverage, () => SelectedCombination is not null)
        ];
        AddPane(layout, 0, "地图组合", combinations, combinationActions);
        Closing += (_, _) => FinishRename();

        members.DisplayMemberPath = nameof(Choice.Label);
        members.SelectionChanged += (_, _) => { if (!refreshingMemberRows) ShowMember(); };
        members.PreviewMouseLeftButtonDown += (_,e) => { press=e.GetPosition(members); dragged=ItemAt(members,e.OriginalSource)?.Id; };
        members.MouseMove += (_,e) =>
        {
            if (e.LeftButton != MouseButtonState.Pressed || dragged is not Guid id || !Moved(members,e)) return;
            dragged=null;
            DragDrop.DoDragDrop(members,new DataObject("EasyHikingMember",id.ToString()),DragDropEffects.Move);
        };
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
                Move(Guid.Parse(id),index < 0 ? draft.Members.Length-1 : index);
            }
        };
        bool CanMoveUp() => draft is not null && members.SelectedIndex > 0;
        bool CanMoveDown() => draft is not null && members.SelectedIndex >= 0 &&
            members.SelectedIndex < members.Items.Count - 1;
        bool HasMember() => SelectedMember() is not null;
        ActionItem applyMember = new("应用成员设置", ApplyMember, HasMember);
        AddPane(layout, 1, "成员顺序（上方压在下方）", members,
        [
            new("置顶", () => MoveSelected(0), CanMoveUp),
            new("上移", () => MoveSelected(members.SelectedIndex - 1), CanMoveUp),
            new("下移", () => MoveSelected(members.SelectedIndex + 1), CanMoveDown),
            new("置底", () => MoveSelected(int.MaxValue), CanMoveDown),
            new("设置透明度…", SetMemberOpacity, HasMember),
            new("移除", Remove, HasMember)
        ], extraMenuAction: applyMember);

        formats.ItemsSource = new[] { "全部", "GOL", "MAP", "PMTiles", "MBTiles", "XYZ", "在线图源" };
        formats.SelectedIndex = (int)sourceFormat+1;
        formats.SelectionChanged += (_,_) => ListFiles();
        files.DisplayMemberPath = nameof(UnifiedMapFile.Display);
        files.MouseDoubleClick += (_,_) => AddSelected();
        files.PreviewMouseLeftButtonDown += (_,e) => press=e.GetPosition(files);
        files.MouseMove += (_,e) =>
        {
            if (e.LeftButton != MouseButtonState.Pressed || !Moved(files,e) || files.SelectedItems.Count==0) return;
            var ids = string.Join(";",files.SelectedItems.OfType<UnifiedMapFile>().Select(file=>file.Id));
            DragDrop.DoDragDrop(files,new DataObject("EasyHikingFiles",ids),DragDropEffects.Copy);
        };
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
    private bool Moved(IInputElement target, MouseEventArgs e) =>
        (e.GetPosition(target)-press).Length > SystemParameters.MinimumHorizontalDragDistance;

    private sealed record ActionItem(string Text, Action Click, Func<bool>? CanExecute = null);
    private Choice? SelectedCombination => (combinations.SelectedItem as ListBoxItem)?.Tag as Choice;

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
    private void ListMembers(Guid? select = null, bool preserveEditor = false)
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
        var item = SelectedCombination;
        if(item is null)return;
        var original=draft;
        var legacy=inventory.Legacy.FirstOrDefault(value=>value.Id==item.Id);
        var copy=new UnifiedMapCombination(Guid.NewGuid(),(original?.Name??legacy?.Name??"地图组合")+" 副本",
            original?.Members.Select(member=>member with {Id=Guid.NewGuid()}).ToArray()
            ?? legacy?.Members.DistinctBy(member=>member.FileId).Select(member=>member with{Id=Guid.NewGuid()}).ToArray()??[]);
        if (!Persist(copy.Id, copy)) return;
        drafts.Add(copy); ListCombinations(copy.Id);
    }
    private void Rename()
    {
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
        if(draft is null || MessageBox.Show(this,$"从图源库删除「{draft.Name}」？","删除地图组合",
            MessageBoxButton.YesNo,MessageBoxImage.Question,MessageBoxResult.No)!=MessageBoxResult.Yes)return;
        if (Persist(draft.Id, null)) { drafts.Remove(draft); ListCombinations(); }
    }
    private void Details()
    {
        if(draft is not null)status.Text=$"{draft.Name} · {draft.Members.Length} 个成员 · {draft.Id}";
        else if(SelectedCombination is { } choice)status.Text=choice.Label+" · "+choice.Id;
    }
    private void Coverage()
    {
        var catalog=new MapsforgeCatalog(new ApplicationDataPaths().RootDirectory).Read();
        if(SelectedCombination is not { } selected)return;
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
        if (Replace(draft with{Members=[..additions,..draft.Members]})) ListMembers(additions[0].Id);
    }
    private void Remove()
    {
        if(draft is null || members.SelectedItem is not Choice selected)return;
        if (Replace(draft with{Members=draft.Members.Where(member=>member.Id!=selected.Id).ToArray()})) ListMembers();
    }
    private void MoveSelected(int index) { if(members.SelectedItem is Choice value)Move(value.Id,index); }
    private void Move(Guid id,int index)
    {
        if(draft is null)return;
        var ordered=draft.Members.ToList();
        var current=ordered.FindIndex(member=>member.Id==id);
        if(current<0)return;
        var member=ordered[current];ordered.RemoveAt(current);ordered.Insert(Math.Clamp(index,0,ordered.Count),member);
        if (Replace(draft with{Members=ordered.ToArray()})) ListMembers(id);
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
        var mapName = library.GetValueOrDefault(member.FileId)?.Name ?? "当前成员地图";
        var input = FavoritesDialogs.Prompt(this, "设置透明度",
            $"{mapName}\n不透明度（%）    0 完全透明，100 完全不透明", OpacityText(member.Opacity));
        if (input is null || !TryReadOpacity(input, out var percentage)) return;
        var change = member with { Opacity = percentage / 100 };
        if (SaveMember(change, preserveEditor: true)) opacity.Text = OpacityText(change.Opacity);
    }

    private void ApplyMember()
    {
        if (SelectedMember() is not { } member || !TryReadOpacity(opacity.Text, out var percentage)) return;
        var change=member with { Enabled=enabled.IsChecked==true,Opacity=percentage/100,Role=(UnifiedMapRole)Math.Max(0,role.SelectedIndex),
            ThemeId = themes.IsEnabled ? (themes.SelectedItem as ThemeChoice)?.Id : member.ThemeId,
            Mode = themes.IsEnabled ? (modes.SelectedItem as ThemeChoice)?.Id : member.Mode,
            Categories = categories.IsEnabled
                ? categories.Text.Split([',', '，'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                : member.Categories };
        SaveMember(change);
    }

    private bool SaveMember(UnifiedMapMember change, bool preserveEditor = false)
    {
        if (draft is null || !Replace(draft with
            { Members = draft.Members.Select(value => value.Id == change.Id ? change : value).ToArray() })) return false;
        ListMembers(change.Id, preserveEditor);
        return true;
    }
    private bool Persist(Guid id, UnifiedMapCombination? replacement)
    {
        try
        {
            var state = app.MapRegistry.Read().State;
            var combinations = state.Combinations.ToList();
            var index = combinations.FindIndex(item => item.Id == id);
            if (replacement is null)
            {
                if (index >= 0) combinations.RemoveAt(index);
            }
            else if (index >= 0) combinations[index] = replacement;
            else combinations.Add(replacement);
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
