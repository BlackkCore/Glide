using System.Diagnostics;
using DialogHostAvalonia;
using HAlign = Avalonia.Layout.HorizontalAlignment;

namespace v2rayN.Desktop.Views;

/// <summary>
/// "Choose apps for routing": pick running apps and send them through the proxy or direct, instead of
/// typing process rules. Writes two rules at the top of the current routing ("Glide: apps …").
/// Process rules are applied by sing-box, which Glide uses for "Capture all apps (TUN)".
/// </summary>
public sealed class AppRoutingSheet : UserControl
{
    private const string ProxyRemarks = Global.AppRoutingProxyRemarks;
    private const string DirectRemarks = Global.AppRoutingDirectRemarks;

    // Windows' own processes: never what people mean by "apps", and routing them only causes trouble.
    private static readonly HashSet<string> SystemProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer", "svchost", "dwm", "TextInputHost", "ApplicationFrameHost", "ShellExperienceHost",
        "StartMenuExperienceHost", "SearchHost", "SearchApp", "SystemSettings", "LockApp", "RuntimeBroker",
        "ShellHost", "Widgets", "WidgetService", "ctfmon", "sihost", "taskhostw", "CrossDeviceResume",
    };

    private sealed record AppEntry(string Exe, string Name, Grid Row, CheckBox Box, Button Remove, Border Badge, TextBlock Assignment);
    private sealed record RemovalUndo(string RoutingId, string PreviousRules, string SavedRules, AppEntry Entry);

    private readonly MainWindowViewModel _main;
    private readonly List<AppEntry> _entries = [];
    private readonly StackPanel _list = new();
    private readonly TextBox _search = new() { PlaceholderText = ResUI.TbSearchApps };
    private readonly CheckBox _assignedOnly = new() { Content = ResUI.TbAssignedAppsOnly };
    private readonly TextBlock _empty = Muted(string.Empty);
    private readonly TextBlock _status = Muted(string.Empty);
    private readonly Button _removeAll;
    private readonly TextBlock _removalStatus = new() { TextWrapping = TextWrapping.Wrap };
    private readonly Grid _undoRow = new() { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 8, IsVisible = false };
    private RemovalUndo? _undo;
    private bool _editingRules;

    public AppRoutingSheet(MainWindowViewModel main)
    {
        _main = main;
        Width = 600;
        var panel = new StackPanel { Margin = new Thickness(24, 22), Spacing = 12 };
        var title = new TextBlock { Text = ResUI.TbAppRouting };
        title.Classes.Add("h2");
        panel.Children.Add(title);
        panel.Children.Add(Muted(ResUI.TipAppRoutingChoose));
        var tunNote = Muted(ResUI.TipAppRoutingTun);
        // Red while TUN is off: the rules are saved but nothing applies them yet.
        if (!AppManager.Instance.Config.TunModeItem.EnableTun)
        {
            tunNote.Classes.Remove("muted");
            tunNote.Bind(TextBlock.ForegroundProperty, tunNote.GetResourceObservable("AppBadFgBrush"));
            tunNote.FontWeight = FontWeight.Medium;
        }
        if (!AppManager.Instance.Config.TunModeItem.EnableTun)
        {
            panel.Children.Add(tunNote);
        }

        // Search, then a list of real checkboxes, then a way to add an app that isn't running.
        _search.TextChanged += (_, _) => Filter();
        var tools = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 8 };
        var browse = MakeButton(ResUI.TbBrowseForApp, BrowseAsync);
        Grid.SetColumn(browse, 1);
        tools.Children.Add(_search);
        tools.Children.Add(browse);
        panel.Children.Add(tools);
        _assignedOnly.IsCheckedChanged += (_, _) => Filter();
        panel.Children.Add(_assignedOnly);

        var listContent = new Grid();
        listContent.Children.Add(new ScrollViewer { Content = _list, MaxHeight = 320 });
        _empty.Margin = new Thickness(12, 16);
        listContent.Children.Add(_empty);
        var listBorder = new Border
        {
            Child = listContent,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(4),
        };
        listBorder.Bind(Border.BorderBrushProperty, listBorder.GetResourceObservable("AppBorderBrush"));
        listBorder.Bind(Border.BackgroundProperty, listBorder.GetResourceObservable("AppSurfaceBrush"));
        panel.Children.Add(listBorder);

        _status.IsVisible = false;
        panel.Children.Add(_status);
        var undo = MakeButton(ResUI.TbUndoAppRule, UndoRemovalAsync);
        Grid.SetColumn(undo, 1);
        _undoRow.Children.Add(_removalStatus);
        _undoRow.Children.Add(undo);
        var undoNotice = new Border { Child = _undoRow, IsVisible = false };
        undoNotice.Classes.Add("tile");
        undoNotice.Bind(IsVisibleProperty, _undoRow.GetObservable(IsVisibleProperty));
        panel.Children.Add(undoNotice);

        // Wraps onto a second line when the labels are long (Persian), instead of running off the sheet.
        var buttons = new WrapPanel { ItemSpacing = 8, LineSpacing = 8, HorizontalAlignment = HAlign.Right };
        buttons.Children.Add(MakeButton(ResUI.TbThroughProxy, () => ApplyAsync(Global.ProxyTag, ProxyRemarks, DirectRemarks)));
        buttons.Children.Add(MakeButton(ResUI.TbDirect, () => ApplyAsync(Global.DirectTag, DirectRemarks, ProxyRemarks)));
        _removeAll = MakeButton(ResUI.TbRemoveAppRules, RemoveAsync);
        buttons.Children.Add(_removeAll);
        buttons.Children.Add(MakeButton(ResUI.TbClose, () => { Close(); return Task.CompletedTask; }));
        panel.Children.Add(buttons);
        Content = panel;
    }

    public async Task LoadAsync()
    {
        // Apps with a window, one entry per program, by program name (never window titles, which can
        // be private, like a browser tab). Glide, its engines and Windows' own processes left out.
        var self = Process.GetCurrentProcess().ProcessName;
        var running = Process.GetProcesses()
            .Where(p => { try { return p.MainWindowHandle != IntPtr.Zero && p.ProcessName != self && !SystemProcesses.Contains(p.ProcessName); } catch { return false; } })
            .GroupBy(p => p.ProcessName, StringComparer.OrdinalIgnoreCase)
            .Select(g => ($"{g.Key}.exe", ProgramName(g.First())))
            .ToList();
        // Apps that already have a rule stay in the list even when they aren't running.
        var routing = await ConfigHandler.GetDefaultRouting(AppManager.Instance.Config);
        var rules = JsonUtils.Deserialize<List<RulesItem>>(routing.RuleSet) ?? [];
        var ruled = rules.Where(r => r.Remarks is ProxyRemarks or DirectRemarks).SelectMany(r => r.Process ?? []);
        foreach (var exe in ruled.Where(e => running.All(r => !r.Item1.Equals(e, StringComparison.OrdinalIgnoreCase))))
        {
            running.Add((exe, Path.GetFileNameWithoutExtension(exe)));
        }
        _entries.Clear();
        _list.Children.Clear();
        foreach (var (exe, name) in running.OrderBy(r => r.Item2, StringComparer.CurrentCultureIgnoreCase))
        {
            AddEntry(exe, name, false);
        }
        ShowStatus(rules);
        _assignedOnly.IsChecked = _removeAll.IsEnabled;
    }

    private void AddEntry(string exe, string name, bool isChecked)
    {
        if (_entries.FirstOrDefault(e => e.Exe.Equals(exe, StringComparison.OrdinalIgnoreCase)) is { } existing)
        {
            existing.Box.IsChecked = isChecked || existing.Box.IsChecked == true;
            return;
        }
        var label = new StackPanel { Spacing = 0 };
        label.Children.Add(new TextBlock { Text = name, FontWeight = FontWeight.Medium, TextTrimming = TextTrimming.CharacterEllipsis });
        var exeLine = new TextBlock { Text = exe, TextTrimming = TextTrimming.CharacterEllipsis };
        exeLine.Bind(TextBlock.FontSizeProperty, exeLine.GetResourceObservable("AppFontCaption"));
        exeLine.Classes.Add("faint");
        label.Children.Add(exeLine);
        var assignment = new TextBlock { Text = ResUI.TbAppRoutingUseProfile };
        var badge = new Border { Child = assignment };
        badge.Classes.Add("badge");
        var box = new CheckBox { Content = label, IsChecked = isChecked, Margin = new Thickness(2, 1) };
        var remove = new Button { Content = ResUI.TbRemoveAppRule, IsVisible = false, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };
        remove.Bind(ThemeProperty, remove.GetResourceObservable("BorderlessButton"));
        Avalonia.Automation.AutomationProperties.SetName(remove, $"{ResUI.TbRemoveAppRule} ({name})");
        var row = new Grid { ColumnDefinitions = new("*,Auto,Auto"), ColumnSpacing = 8, Margin = new Thickness(8, 4), MinHeight = 42 };
        Grid.SetColumn(badge, 1);
        Grid.SetColumn(remove, 2);
        row.Children.Add(box);
        row.Children.Add(badge);
        row.Children.Add(remove);
        var entry = new AppEntry(exe, name, row, box, remove, badge, assignment);
        remove.Click += async (_, _) => await RemoveAppAsync(entry);
        _entries.Add(entry);
        _list.Children.Add(row);
        Filter();
    }

    private void Filter()
    {
        var term = _search.Text?.Trim() ?? "";
        var assignedOnly = _assignedOnly.IsChecked == true;
        foreach (var entry in _entries)
        {
            entry.Row.IsVisible = (!assignedOnly || entry.Remove.IsVisible) && (term.Length == 0
                || entry.Name.Contains(term, StringComparison.CurrentCultureIgnoreCase)
                || entry.Exe.Contains(term, StringComparison.OrdinalIgnoreCase));
        }
        _empty.IsVisible = !_entries.Any(e => e.Row.IsVisible);
        _empty.Text = term.Length == 0 && assignedOnly ? ResUI.TipNoAssignedApps : ResUI.TipNoMatchingApps;
    }

    // "Browse for app…": pick any program, running or not.
    private async Task BrowseAsync()
    {
        var top = TopLevel.GetTopLevel(this);
        if (top == null)
        {
            return;
        }
        var files = await top.StorageProvider.OpenFilePickerAsync(new Avalonia.Platform.Storage.FilePickerOpenOptions
        {
            AllowMultiple = false,
            FileTypeFilter = [new Avalonia.Platform.Storage.FilePickerFileType(ResUI.TbPrograms) { Patterns = ["*.exe"] }],
        });
        var path = files.FirstOrDefault()?.Path is { IsFile: true } uri ? uri.LocalPath : null;
        if (path.IsNullOrEmpty())
        {
            return;
        }
        string name;
        try
        {
            name = FileVersionInfo.GetVersionInfo(path).FileDescription is { Length: > 0 } d ? d : Path.GetFileNameWithoutExtension(path);
        }
        catch
        {
            name = Path.GetFileNameWithoutExtension(path);
        }
        AddEntry(Path.GetFileName(path), name, true);
        _assignedOnly.IsChecked = false;
        _search.Text = string.Empty;
        Filter();
    }

    private async Task ApplyAsync(string outboundTag, string remarks, string otherRemarks)
    {
        var picked = _entries.Where(e => e.Row.IsVisible && e.Box.IsChecked == true).Select(e => e.Exe).ToList();
        if (picked.Count == 0)
        {
            // Nothing ticked: say so, instead of a button that seems to do nothing.
            ShowMessage(ResUI.TipPickAppsFirst);
            return;
        }
        if (await EditRulesAsync(rules =>
        {
            var target = rules.FirstOrDefault(r => r.Remarks == remarks);
            if (target == null)
            {
                target = new RulesItem { Id = Utils.GetGuid(false), OutboundTag = outboundTag, Remarks = remarks, Process = [], Enabled = true };
                rules.Insert(0, target);
            }
            target.Process = (target.Process ?? []).Union(picked, StringComparer.OrdinalIgnoreCase).ToList();
            // An app goes one way only.
            if (rules.FirstOrDefault(r => r.Remarks == otherRemarks) is { Process: { } other } otherRule)
            {
                other.RemoveAll(p => picked.Contains(p, StringComparer.OrdinalIgnoreCase));
                if (other.Count == 0)
                {
                    rules.Remove(otherRule);
                }
            }
            return true;
        }))
        {
            foreach (var entry in _entries)
            {
                entry.Box.IsChecked = false;
            }
        }
    }

    private async Task RemoveAppAsync(AppEntry entry)
    {
        var hadFocus = entry.Remove.IsFocused;
        if (await EditRulesAsync(rules =>
        {
            var removed = false;
            for (var i = rules.Count - 1; i >= 0; i--)
            {
                var rule = rules[i];
                if (rule.Remarks is not (ProxyRemarks or DirectRemarks) || rule.Process is not { } processes
                    || processes.RemoveAll(p => string.Equals(p, entry.Exe, StringComparison.OrdinalIgnoreCase)) == 0)
                {
                    continue;
                }

                removed = true;
                if (processes.Count == 0)
                {
                    rules.RemoveAt(i);
                }
            }
            return removed;
        }, removedApp: entry) && hadFocus)
        {
            if (entry.Row.IsVisible)
            {
                entry.Box.Focus();
            }
            else
            {
                _assignedOnly.Focus();
            }
        }
    }

    private async Task UndoRemovalAsync()
    {
        if (_undo is { } undo && await EditRulesAsync(restore: undo))
        {
            undo.Entry.Remove.Focus();
        }
    }

    private async Task RemoveAsync()
    {
        // Removes every app rule made here at once: ask first, with Cancel as the default.
        if (await Common.UI.ShowYesNo(ResUI.TipRemoveAppRulesConfirm, ResUI.TbDeleteConfirm, ResUI.TbCancel, destructive: true) != Common.ButtonResult.Yes)
        {
            return;
        }
        await EditRulesAsync(rules => rules.RemoveAll(r => r.Remarks is ProxyRemarks or DirectRemarks) > 0);
    }

    private async Task<bool> EditRulesAsync(Func<List<RulesItem>, bool>? edit = null, AppEntry? removedApp = null, RemovalUndo? restore = null)
    {
        if (_editingRules)
        {
            return false;
        }
        _editingRules = true;
        try
        {
            var config = AppManager.Instance.Config;
            var routing = await ConfigHandler.GetDefaultRouting(config);
            var previousRules = routing.RuleSet;
            var rules = JsonUtils.Deserialize<List<RulesItem>>(previousRules) ?? [];
            if (restore != null && (routing.Id != restore.RoutingId || previousRules != restore.SavedRules))
            {
                _undo = null;
                _undoRow.IsVisible = false;
                ShowStatus(rules);
                ShowMessage(ResUI.TipAppRuleUndoUnavailable);
                return false;
            }
            if (restore != null)
            {
                rules = JsonUtils.Deserialize<List<RulesItem>>(restore.PreviousRules) ?? [];
            }
            else if (edit?.Invoke(rules) != true)
            {
                ShowStatus(rules);
                return false;
            }
            routing.RuleSet = restore?.PreviousRules ?? JsonUtils.Serialize(rules, false);
            routing.RuleNum = rules.Count;
            if (await ConfigHandler.SaveRoutingItem(config, routing) != 0)
            {
                ShowMessage(ResUI.TipAppRoutingFailed);
                return false;
            }

            _undo = removedApp == null ? null : new(routing.Id, previousRules, routing.RuleSet, removedApp);
            _undoRow.IsVisible = _undo != null;
            if (removedApp != null)
            {
                _removalStatus.Text = string.Format(ResUI.TipAppRuleRemoved, removedApp.Name);
            }
            ShowStatus(rules);
            // Apply at once.
            await _main.Reload();
            return true;
        }
        catch (Exception ex)
        {
            Logging.SaveLog("AppRouting", ex);
            ShowMessage(ResUI.TipAppRoutingFailed);
            return false;
        }
        finally
        {
            _editingRules = false;
        }
    }

    private void ShowStatus(List<RulesItem> rules)
    {
        foreach (var entry in _entries)
        {
            var rule = rules.FirstOrDefault(r => r.Remarks is ProxyRemarks or DirectRemarks
                && r.Process?.Contains(entry.Exe, StringComparer.OrdinalIgnoreCase) == true);
            entry.Remove.IsVisible = rule != null;
            entry.Badge.Classes.Set("accent", rule is { Enabled: true, Remarks: ProxyRemarks });
            entry.Assignment.Text = rule switch
            {
                { Enabled: true, Remarks: DirectRemarks } => ResUI.TbDirect,
                { Enabled: true, Remarks: ProxyRemarks } => ResUI.TbThroughProxy,
                _ => ResUI.TbAppRoutingUseProfile,
            };
        }
        _removeAll.IsEnabled = rules.Any(r => r.Remarks is ProxyRemarks or DirectRemarks);
        _status.IsVisible = false;
        Filter();
    }

    private void ShowMessage(string text)
    {
        _status.Text = text;
        _status.IsVisible = true;
    }

    // The program's own name ("Telegram Desktop", "Google Chrome") from its file, else the process name.
    private static string ProgramName(Process process)
    {
        try
        {
            var description = process.MainModule?.FileVersionInfo.FileDescription;
            return description is { Length: > 0 } ? description : process.ProcessName;
        }
        catch
        {
            return process.ProcessName;
        }
    }

    private static TextBlock Muted(string text)
    {
        var block = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap };
        block.Classes.Add("muted");
        return block;
    }

    private static Button MakeButton(string text, Func<Task> action)
    {
        var button = new Button { Content = text, MinWidth = 90 };
        button.Click += async (_, _) =>
        {
            try
            {
                await action();
            }
            catch (Exception ex)
            {
                // An exception escaping a click handler would close the app.
                Logging.SaveLog("AppRouting", ex);
            }
        };
        return button;
    }

    private static void Close()
    {
        if (DialogHost.IsDialogOpen(null))
        {
            DialogHost.Close(null);
        }
    }
}
