using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using AgentLimitChecker.App.ViewModels;
using AgentLimitChecker.Core.Providers.Codex;
using AgentLimitChecker.Core.Providers.Grok;
using AgentLimitChecker.Core.Shell;
using AgentLimitChecker.Core.Updates;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using ColorConverter = System.Windows.Media.ColorConverter;

namespace AgentLimitChecker.App.Views;

public partial class PopoverWindow : Window
{
    private readonly ShellController? controller;
    private readonly Action quit;
    private readonly UpdateMonitor? updates;
    private readonly Action? showUpdate;
    private readonly PopoverViewModel model = new();
    private readonly List<(string Label, TextBox Input)> nameInputs = [];
    private readonly List<(string Id, TextBlock Label, TextBlock Supplement, CheckBox Switch)> codexVisibilityFields = [];
    private readonly List<(string Label, TextBlock Name, CheckBox Switch)> grokVisibilityFields = [];
    private ShellSnapshot? snapshot;
    private bool updating;
    private IReadOnlyDictionary<string, string> bridgeSupplements = new Dictionary<string, string>();
    private int bridgeReadVersion;
    public bool HideOnDeactivate { get; set; } = true;
    public event Action? HideRequested;

    public PopoverWindow(ShellController? controller, Action quit, UpdateMonitor? updates = null, Action? showUpdate = null)
    {
        this.controller = controller;
        this.quit = quit;
        this.updates = updates;
        this.showUpdate = showUpdate;
        InitializeComponent();
        DataContext = model;
        if (updates is not null) updates.Changed += OnUpdateChanged;
        Closed += (_, _) => { if (updates is not null) updates.Changed -= OnUpdateChanged; };
        IsVisibleChanged += (_, _) => { if (snapshot is not null) RefreshBridgeSupplements(snapshot); };
    }

    public void UpdateSnapshot(ShellSnapshot value, double? now = null)
    {
        Dispatcher.VerifyAccess();
        snapshot = value;
        updating = true;
        try
        {
            ApplyTheme(value.Theme);
            model.Update(value, now ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            Interval.SelectedValue = value.Settings.PollingIntervalSec.ToString(System.Globalization.CultureInfo.InvariantCulture);
            AutoLaunch.IsChecked = value.AutoLaunchEnabled;
            CheckUpdatesOnStartup.IsChecked = value.Settings.CheckForUpdatesOnStartup;
            UpdateUpdateControls();
            var config = value.Settings.Ntfy;
            if (!TopicUrl.IsKeyboardFocusWithin) TopicUrl.Text = config.TopicUrl;
            if (!AccessToken.IsKeyboardFocusWithin) AccessToken.Password = config.AccessToken;
            NotifyFiveHour.IsChecked = config.NotifyFiveHour;
            NotifyWeekly.IsChecked = config.NotifyWeekly;
            NotifyExpiry.IsChecked = config.NotifyResetCreditsExpiry;
            NtfyStatus.Text = PopoverPresentation.NtfyStatus(config);
            UpdateAccountVisibility(value);
            UpdateGrokAccountVisibility(value);
            UpdateNames(value);
        }
        finally { updating = false; }
        RefreshBridgeSupplements(value);
    }

    public void OpenSettings(bool open)
    {
        model.SettingsOpen = open;
        SettingsButton.Background = open ? (Brush)Resources["Hover"] : Brushes.Transparent;
        if (snapshot is not null) RefreshBridgeSupplements(snapshot);
    }

    // 定義ファイルは UI スレッドの外で読む。読み始めるのは、補足が見える設定パネルを表示しているあいだだけである。
    // 設定パネルを閉じるかポップオーバーを隠したら補足を消し、開き直したときに変更前の内容を出さない。
    private async void RefreshBridgeSupplements(ShellSnapshot value)
    {
        var version = ++bridgeReadVersion;
        if (!model.SettingsOpen || !IsVisible)
        {
            if (bridgeSupplements.Count > 0) ApplyBridgeSupplements(new Dictionary<string, string>());
            return;
        }
        var accounts = value.DiscoveredCodexAccounts;
        var missingLabels = value.Settings.HiddenCodexAccounts
            .Where(label => accounts.All(a => a.Label != label)).ToArray();
        var userHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        IReadOnlyDictionary<string, string> supplements;
        try { supplements = await Task.Run(() => BridgeAccountUsage.GetSupplements(accounts, missingLabels, userHome)); }
        catch (Exception error) when (error is System.IO.IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return;
        }
        // 待つあいだに次の読み取りが始まったか、設定パネルを閉じたか隠したときは、古い結果を当てない。
        if (version == bridgeReadVersion) ApplyBridgeSupplements(supplements);
    }

    private void ApplyBridgeSupplements(IReadOnlyDictionary<string, string> supplements)
    {
        bridgeSupplements = supplements;
        if (snapshot is null) return;
        var wasUpdating = updating;
        updating = true;
        try { UpdateAccountVisibility(snapshot); }
        finally { updating = wasUpdating; }
    }

    private void ApplyTheme(string theme)
    {
        var light = theme == "light";
        var colors = new Dictionary<string, string>
        {
            ["Bg"] = light ? "#f7f7f7" : "#1e1e1e", ["Panel"] = light ? "#ffffff" : "#262626",
            ["Text"] = light ? "#202124" : "#e6e6e6", ["Muted"] = light ? "#6f7378" : "#8a8a8a",
            ["Label"] = light ? "#4f5358" : "#b0b0b0", ["Button"] = light ? "#3c4043" : "#cfcfcf",
            ["Hover"] = light ? "#143c4043" : "#14ffffff", ["Field"] = light ? "#ffffff" : "#1e1e1e",
            ["FieldBorder"] = light ? "#d7dce0" : "#3a3a3a", ["Track"] = light ? "#1f3c4043" : "#14ffffff",
            ["ErrorBg"] = light ? "#1ff57c00" : "#1aff9800", ["ErrorBorder"] = light ? "#f57c00" : "#ff9800",
            ["ErrorTitle"] = light ? "#b85d00" : "#ffb74d", ["ErrorText"] = light ? "#3c4043" : "#d0d0d0"
        };
        foreach (var (key, color) in colors) Resources[key] = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
        if (model.SettingsOpen) SettingsButton.Background = (Brush)Resources["Hover"];
    }

    private void UpdateAccountVisibility(ShellSnapshot value)
    {
        ClaudeVisible.IsChecked = value.ShowClaude;
        var accounts = value.DiscoveredCodexAccounts;
        var labels = accounts.Select(a => a.Label).Concat(value.Settings.HiddenCodexAccounts
            .Where(label => accounts.All(a => a.Label != label))).ToArray();
        if (!labels.SequenceEqual(codexVisibilityFields.Select(field => field.Id)))
        {
            codexVisibilityFields.Clear();
            CodexVisibilityFields.Children.Clear();
            foreach (var accountLabel in labels)
            {
                var row = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };
                var primary = new Grid();
                var label = new TextBlock
                {
                    FontSize = 12, VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 40, 0), TextWrapping = TextWrapping.Wrap
                };
                label.SetResourceReference(TextBlock.ForegroundProperty, "Label");
                var supplement = new TextBlock
                {
                    FontSize = 10, LineHeight = 13.5, Margin = new Thickness(0, 1, 40, 0),
                    TextWrapping = TextWrapping.Wrap
                };
                var check = new CheckBox
                {
                    Style = (Style)Resources["Switch"], HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
                    Tag = accountLabel
                };
                check.Click += OnCodexAccountVisible;
                primary.Children.Add(label);
                primary.Children.Add(check);
                row.Children.Add(primary);
                row.Children.Add(supplement);
                CodexVisibilityFields.Children.Add(row);
                codexVisibilityFields.Add((accountLabel, label, supplement, check));
            }
        }
        for (var i = 0; i < labels.Length; i++)
        {
            // 行は検出したアカウントの順に並び、その後ろに見つからないラベルが続く。
            var account = i < accounts.Count ? accounts[i] : null;
            var (_, label, supplement, check) = codexVisibilityFields[i];
            var name = account is null ? labels[i] + " (見つかりません)" :
                value.Settings.CodexAccountNames.GetValueOrDefault(account.Label)
                ?? CodexHomes.AccountDisplayName(account, accounts);
            var supplementText = bridgeSupplements.GetValueOrDefault(account?.Id ?? labels[i]);
            label.Text = name;
            supplement.Text = supplementText ?? "";
            supplement.Visibility = string.IsNullOrEmpty(supplementText) ? Visibility.Collapsed : Visibility.Visible;
            supplement.SetResourceReference(TextBlock.ForegroundProperty,
                supplementText?.Contains("(定義で無効)", StringComparison.Ordinal) == true ? "ErrorTitle" : "Muted");
            System.Windows.Automation.AutomationProperties.SetName(check, name);
            check.IsChecked = !value.Settings.HiddenCodexAccounts.Contains(labels[i]);
        }
    }

    // 見つからない Grok Build のホームは行を出さない。見つかったホームだけを切り替えられる。
    private void UpdateGrokAccountVisibility(ShellSnapshot value)
    {
        var accounts = value.DiscoveredGrokAccounts;
        if (!accounts.Select(a => a.Label).SequenceEqual(grokVisibilityFields.Select(field => field.Label)))
        {
            grokVisibilityFields.Clear();
            GrokVisibilityFields.Children.Clear();
            foreach (var account in accounts)
            {
                var row = new Grid { Margin = new Thickness(0, 0, 0, 8) };
                var name = new TextBlock
                {
                    FontSize = 12, VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 40, 0), TextWrapping = TextWrapping.Wrap
                };
                name.SetResourceReference(TextBlock.ForegroundProperty, "Label");
                var check = new CheckBox
                {
                    Style = (Style)Resources["Switch"], HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
                    Tag = account.Label
                };
                check.Click += OnGrokAccountVisible;
                row.Children.Add(name);
                row.Children.Add(check);
                GrokVisibilityFields.Children.Add(row);
                grokVisibilityFields.Add((account.Label, name, check));
            }
        }
        for (var i = 0; i < accounts.Count; i++)
        {
            var (_, name, check) = grokVisibilityFields[i];
            var text = GrokHomes.AccountDisplayName(accounts[i].Label);
            name.Text = text;
            System.Windows.Automation.AutomationProperties.SetName(check, text);
            check.IsChecked = !value.Settings.HiddenGrokAccounts.Contains(accounts[i].Label);
        }
    }

    private async void OnGrokAccountVisible(object sender, RoutedEventArgs e)
    {
        if (!updating && controller is not null && sender is CheckBox { Tag: string label } check)
            await controller.SetGrokAccountVisible(label, check.IsChecked == true);
    }

    private async void OnClaudeVisible(object sender, RoutedEventArgs e)
    {
        if (!updating && controller is not null) await controller.SetClaudeVisible(ClaudeVisible.IsChecked == true);
    }

    private async void OnCodexAccountVisible(object sender, RoutedEventArgs e)
    {
        if (!updating && controller is not null && sender is CheckBox { Tag: string label } check)
            await controller.SetCodexAccountVisible(label, check.IsChecked == true);
    }

    private void UpdateNames(ShellSnapshot value)
    {
        var accounts = value.CodexAccounts.Where(a => !string.IsNullOrEmpty(a.Account.Label)).ToArray();
        var labels = accounts.Select(a => a.Account.Label).ToArray();
        if (!labels.SequenceEqual(nameInputs.Select(field => field.Label)))
        {
            nameInputs.Clear(); NameFields.Children.Clear();
            foreach (var account in accounts)
            {
                var field = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };
                var label = new TextBlock { Text = account.Account.Label, FontSize = 11, Margin = new Thickness(0, 0, 0, 4) };
                label.SetResourceReference(TextBlock.ForegroundProperty, "Label");
                var input = new TextBox { MaxLength = 40, Tag = account.Account.Label, ToolTip = account.DefaultName };
                System.Windows.Automation.AutomationProperties.SetName(input, account.Account.Label);
                input.LostKeyboardFocus += OnAccountName;
                input.KeyDown += (_, e) => { if (e.Key == Key.Enter) SaveName(input); };
                field.Children.Add(label); field.Children.Add(input);
                NameFields.Children.Add(field); nameInputs.Add((account.Account.Label, input));
            }
        }
        for (var i = 0; i < accounts.Length; i++)
        {
            var input = nameInputs[i].Input;
            if (!input.IsKeyboardFocusWithin) input.Text = accounts[i].CustomName ?? "";
        }
        NamesGroup.Visibility = accounts.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnSettings(object sender, RoutedEventArgs e) => OpenSettings(!model.SettingsOpen);
    private async void OnRefresh(object sender, RoutedEventArgs e) { if (controller is not null) await controller.RefreshNowAsync(); }
    private async void OnLogin(object sender, RoutedEventArgs e)
    {
        if (controller is not null && ((FrameworkElement)sender).DataContext is ServiceViewModel service)
            await controller.OpenLoginAsync(service.Target, service.AccountId);
    }
    private async void OnDefaultLogin(object sender, RoutedEventArgs e)
    {
        if (controller is not null && snapshot is not null) await controller.OpenLoginAsync("codex", snapshot.CodexDefaultAccount.Id);
    }
    private void OnInterval(object sender, SelectionChangedEventArgs e)
    {
        if (!updating && Interval.SelectedValue is string seconds && int.TryParse(seconds, out var value)) controller?.SetPollingInterval(value);
    }
    private void OnAutoLaunch(object sender, RoutedEventArgs e) { if (!updating) controller?.SetAutoLaunch(AutoLaunch.IsChecked == true); }
    private void OnUpdateChanged(UpdateMonitorSnapshot value) => Dispatcher.BeginInvoke(UpdateUpdateControls);
    private void UpdateUpdateControls()
    {
        CheckUpdatesButton.IsEnabled = updates is not null && !updates.Snapshot.Checking;
        CheckUpdatesButton.Content = updates?.Snapshot.Checking == true ? "確認しています…" : "アップデートを確認";
        UpdateStatus.Text = updates?.Snapshot.StatusText ?? "";
    }
    private void OnCheckUpdatesSetting(object sender, RoutedEventArgs e)
    {
        if (!updating) controller?.SetCheckForUpdatesOnStartup(CheckUpdatesOnStartup.IsChecked == true);
    }
    private async void OnCheckUpdates(object sender, RoutedEventArgs e)
    {
        if (updates is null) return;
        await updates.CheckAsync();
        if (updates.Snapshot.Available is not null)
        {
            HideRequested?.Invoke();
            showUpdate?.Invoke();
        }
    }
    private void OnAccountName(object sender, KeyboardFocusChangedEventArgs e) => SaveName((TextBox)sender);
    private void SaveName(TextBox input)
    {
        if (!updating && input.Tag is string label && snapshot?.CodexAccounts.FirstOrDefault(a => a.Account.Label == label)?.CustomName != input.Text)
            controller?.SetAccountName(label, input.Text);
    }
    private void OnNtfyText(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (!updating && TopicUrl.Text != snapshot?.Settings.Ntfy.TopicUrl)
            controller?.SetNtfySettings(new JsonObject { ["topicUrl"] = TopicUrl.Text });
    }
    private void OnToken(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (!updating && AccessToken.Password != snapshot?.Settings.Ntfy.AccessToken)
            controller?.SetNtfySettings(new JsonObject { ["accessToken"] = AccessToken.Password });
    }
    private void OnNtfySwitch(object sender, RoutedEventArgs e)
    {
        if (!updating && sender is CheckBox { Tag: string key } check)
            controller?.SetNtfySettings(new JsonObject { [key] = check.IsChecked == true });
    }
    private void OnQuit(object sender, RoutedEventArgs e) => quit();
    private void OnDeactivated(object? sender, EventArgs e) { if (HideOnDeactivate) HideRequested?.Invoke(); }
    private void OnPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { e.Handled = true; HideRequested?.Invoke(); }
    }
    private void OnBarSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var grid = (Grid)sender;
        if (grid.Children[1] is Border fill && grid.Tag is double fraction) fill.Width = grid.ActualWidth * fraction;
    }
    private void OnMetersLoaded(object sender, RoutedEventArgs e)
    {
        var items = (ItemsControl)sender;
        if (items.Items.Count == 0 || items.DataContext is ServiceViewModel { Credits.Count: > 0 }) return;
        var container = items.ItemContainerGenerator.ContainerFromIndex(items.Items.Count - 1);
        if (container is null) return;
        var panel = FindVisual<StackPanel>(container);
        if (panel is not null) panel.Margin = new Thickness(0);
    }
    private static T? FindVisual<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match) return match;
            if (FindVisual<T>(child) is { } nested) return nested;
        }
        return null;
    }
}
