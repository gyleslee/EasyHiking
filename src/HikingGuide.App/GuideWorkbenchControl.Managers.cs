using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using HikingGuide.Core.Guides;

namespace HikingGuide.App;

public sealed partial class GuideWorkbenchControl
{
    private void ManagePlans() => ManageNames(true);
    private void ManageLocations() => ManageNames(false);

    private void ManageNames(bool plans)
    {
        if (_project is not { } project || !CommitEdits()) return;
        var settings = Host.GlobalSettingsService.Current;
        var list = new ListBox { HorizontalContentAlignment = HorizontalAlignment.Stretch };
        var panel = new DockPanel { Margin = new(10) };
        var buttons = new WrapPanel();
        DockPanel.SetDock(buttons,Dock.Bottom);
        panel.Children.Add(buttons);
        panel.Children.Add(list);
        var window = new Window { Owner = Window.GetWindow(this), Content = panel,
            Title = plans ? "行进方案管理" : "地点情况管理（移除不删除已填值）",
            Height = plans ? 290 : 350, MinHeight = 210,
            WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var pos = plans ? settings.GuidePlanPosition : settings.GuideLocationPosition;
        if (pos is [var x,var y] && x >= SystemParameters.VirtualScreenLeft && y >= SystemParameters.VirtualScreenTop &&
            x+140 < SystemParameters.VirtualScreenLeft+SystemParameters.VirtualScreenWidth &&
            y+50 < SystemParameters.VirtualScreenTop+SystemParameters.VirtualScreenHeight)
        {
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Left = x; window.Top = y;
        }
        var data = project.GuideData;
        var locations = data.Settings.LocationConditions;
        GuideTravelPlan[] Ordered() => data.Plans.OrderBy(p => p.Order).ToArray();
        Guid Selected() => list.SelectedItem is ListBoxItem { Tag: Guid id } ? id : Guid.Empty;
        var preset = new ComboBox { IsEditable = true, ItemsSource = GuideDataReconciler.LocationPresets, Width = 155 };
        if (!plans) buttons.Children.Add(preset);
        void Fill(Guid selected)
        {
            list.Items.Clear();
            void Add(Guid id,string text,string suffix)
            {
                var item = new ListBoxItem { Tag = id, Content = text + suffix, ToolTip = text };
                list.Items.Add(item);
                if (id == selected) list.SelectedItem = item;
            }
            if (plans)
            {
                var all = Ordered();
                for (int i=0;i<all.Length;i++)
                    Add(all[i].PlanId, all[i].DisplayName(i), all[i].NeedsReview ? "（需重新确认）" : "");
            }
            else foreach (var l in locations.Where(l => l.IsActive).OrderBy(l => l.Order)) Add(l.DefinitionId,l.Name,"");
            if (list.SelectedIndex < 0 && list.Items.Count > 0) list.SelectedIndex = 0;
        }
        void Changed(Guid selected)
        {
            SaveSoon(); RefreshRows(); Fill(selected);
        }
        Func<bool>? finish = null;
        void Edit(bool add)
        {
            var id = add ? Guid.Empty : Selected();
            if (!add && id == Guid.Empty) return;
            var row = add ? new ListBoxItem() : (ListBoxItem)list.SelectedItem;
            if (add) { list.Items.Add(row); list.SelectedItem = row; }
            var old = add ? "" : (string)row.ToolTip;
            var editor = new TextBox { Text = old, MaxLength = 80, MinWidth = 160 };
            row.Content = editor;
            list.ScrollIntoView(row);
            buttons.Visibility = Visibility.Collapsed;
            var actions = new WrapPanel();
            DockPanel.SetDock(actions,Dock.Bottom);
            panel.Children.Insert(0,actions);
            void End(Guid chosen)
            {
                finish = null;
                panel.Children.Remove(actions);
                buttons.Visibility = Visibility.Visible;
                Fill(chosen);
            }
            bool Save()
            {
                var value = editor.Text.Trim();
                var all = Ordered();
                var duplicate = plans ? all.Where((p,i) => p.PlanId != id && string.Equals(p.DisplayName(i),value,StringComparison.OrdinalIgnoreCase)).Any()
                    : locations.Any(l => l.IsActive && l.DefinitionId != id && string.Equals(l.Name,value,StringComparison.OrdinalIgnoreCase));
                if (value.Length == 0 || duplicate || value.Any(char.IsControl))
                {
                    MessageBox.Show(window, "请输入非空且不重复的名称。");
                    editor.Focus(); editor.SelectAll(); return false;
                }
                if (value == old) { End(id); return true; }
                project.UpdateGuideData(d =>
                {
                    if (add)
                    {
                        var plan = new GuideTravelPlan { Order = all.Max(p=>p.Order)+1, Name = value };
                        id = plan.PlanId; d.Plans.Add(plan);
                    }
                    else if (plans) all.Single(p=>p.PlanId==id).Name = value;
                    else
                    {
                        var index = locations.FindIndex(l=>l.DefinitionId==id);
                        locations[index] = locations[index] with { Name = value };
                    }
                });
                if (!add) MigrateGuideLayout(plans,id,old,value);
                End(id); SaveSoon(); RefreshRows(); return true;
            }
            finish = Save;
            Button(actions,"保存",()=>{ Save(); return Task.CompletedTask; });
            Button(actions,"取消",()=>{ End(id); return Task.CompletedTask; });
            editor.PreviewKeyDown += (_,e) =>
            {
                if (e.Key == Key.Enter) { e.Handled=true; Save(); }
                else if (e.Key == Key.Escape) { e.Handled=true; End(id); }
            };
            editor.Loaded += (_,_) => { editor.Focus(); editor.SelectAll(); };
        }
        Button(buttons,plans ? "增加方案" : "添加 / 恢复",() =>
        {
            if (plans) Edit(true);
            else
            {
                Guid id = default;
                project.UpdateGuideData(d => id = GuideDataReconciler.AddCondition(d.Settings,preset.Text,
                    GuideDataReconciler.LocationPresets.Contains(preset.Text) ? preset.Text : null).DefinitionId);
                Changed(id);
            }
            return Task.CompletedTask;
        });
        Button(buttons,"重命名",()=>{ Edit(false); return Task.CompletedTask; });
        Button(buttons,plans ? "删除方案" : "移除",() =>
        {
            var id = Selected();
            if (id == Guid.Empty) return Task.CompletedTask;
            if (!plans) project.UpdateGuideData(d=>GuideDataReconciler.RemoveCondition(d.Settings,id));
            else
            {
                if (data.Plans.Count == 1) { MessageBox.Show(window,"至少保留一个方案。"); return Task.CompletedTask; }
                if (MessageBox.Show(window,"确认删除该方案及其每日边界、出发时间和备注？","删除方案",MessageBoxButton.YesNo) != MessageBoxResult.Yes) return Task.CompletedTask;
                project.UpdateGuideData(d =>
                {
                    var all = Ordered();
                    for(int i=0;i<all.Length;i++) all[i].Name ??= all[i].DisplayName(i);
                    d.Plans.RemoveAll(p=>p.PlanId==id);
                });
            }
            Changed(Guid.Empty); return Task.CompletedTask;
        });
        if (plans) Button(buttons,"确认现存每日起点",() =>
        {
            var id = Selected();
            if (ConfirmDailyBoundaries(id,window)) Fill(id);
            return Task.CompletedTask;
        });
        list.PreviewKeyDown += (_,e)=>{ if(e.Key==Key.F2 && finish==null){ e.Handled=true; Edit(false); } };
        list.MouseDoubleClick += (_,e)=>{ if(finish==null && FindAncestor<ListBoxItem>(e.OriginalSource as DependencyObject) != null) Edit(false); };
        window.Closing += (_,e) =>
        {
            if (finish?.Invoke()==false) { e.Cancel=true; return; }
            var b = window.RestoreBounds;
            if (b.IsEmpty) return;
            if (plans) settings.GuidePlanPosition = [b.Left,b.Top];
            else settings.GuideLocationPosition = [b.Left,b.Top];
            _columnWidthsDirty = true;
        };
        Fill(Guid.Empty);
        // Measure once so switching to Save/Cancel does not resize the editor.
        buttons.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        window.Width = window.MinWidth = Math.Ceiling(buttons.DesiredSize.Width)
            + panel.Margin.Left + panel.Margin.Right + 2 * SystemParameters.ResizeFrameVerticalBorderWidth + 12;
        window.ShowDialog();
        _ = FlushColumnWidthsAsync();
    }

    private void MigrateGuideLayout(bool plans,Guid id,string old,string value)
    {
        var settings = Host.GlobalSettingsService.Current;
        var widths = new Dictionary<string,double>(settings.GuideTableColumnWidths);
        foreach (var kind in plans ? new[]{"Plan","Arrival"} : new[]{"Location"})
        {
            var column = _table.Columns.FirstOrDefault(c=>c.SortMemberPath == $"{kind}:{id}");
            var prefix = $"Guide:{kind}:";
            var before = column != null ? _columnWidthKeys[column] : prefix+old;
            var after = prefix+value+(kind=="Arrival" ? "计划抵达时间" : "");
            if (widths.TryGetValue(before,out var width)) widths[after]=width;
            settings.GuideNodeOrder = (settings.GuideNodeOrder ?? []).Select(k=>k==before ? after : k).ToArray();
        }
        settings.GuideTableColumnWidths = widths;
        _columnWidthsDirty = true;
    }
}
