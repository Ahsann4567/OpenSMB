using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Microsoft.Win32;
using OpenSMB.Core.Ipc;
using OpenSMB.Core.Models;
using OpenSMB.Core.Security;
using OpenSMB.UI.Services;
using Wpf = System.Windows;
using WinForms = System.Windows.Forms;

namespace OpenSMB.UI;

public partial class MainWindow : Window
{
    private const string AppVersion = "v1.5.7";
    private const string GitHubRepoUrl = "https://github.com/yeasir19/OpenSMB";
    private const string GitHubReleasesUrl = "https://github.com/yeasir19/OpenSMB/releases";
    private const string GitHubIssuesUrl = "https://github.com/yeasir19/OpenSMB/issues";
    private const string RegistryPrefsPath = @"Software\OpenSMB";
    private const string RegistryRunPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "OpenSMB";
    private const string StartupConfiguredValueName = "StartupConfigured";
    private const string SkippedVersionValueName = "SkippedUpdateVersion";
    private static readonly char[] InvalidShareChars = { '\\', '/', ':', '*', '?', '"', '<', '>', '|' };

    private sealed class EndpointOption
    {
        public string Address { get; init; } = string.Empty;
        public string Label { get; init; } = string.Empty;
        public override string ToString() => Label;
    }

    public sealed class ShareUserPermissionRow
    {
        public string Username { get; set; } = string.Empty;
        public bool IsGroup { get; set; }
        public string TypeDisplay => IsGroup ? "Group" : "User";
        public string AccessLevel { get; set; } = "None";
    }

    public sealed class GroupMemberRow : INotifyPropertyChanged
    {
        private bool _isSelected;
        public string Username { get; init; } = string.Empty;
        public string AuthTypeDisplay { get; init; } = string.Empty;

        public bool IsSelected
        {
            get => _isSelected;
            set
            {
                if (_isSelected != value)
                {
                    _isSelected = value;
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
                }
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
    }

    public sealed class ImportWindowsUserRow : INotifyPropertyChanged
    {
        private bool _isSelected;
        public string Username { get; init; } = string.Empty;
        public string FullName { get; init; } = string.Empty;
        public bool HasEmptyPassword { get; init; }
        public bool IsAlreadyImported { get; init; }
        public bool CanSelect => !IsAlreadyImported;

        public string StatusText => IsAlreadyImported
            ? "Already Imported"
            : HasEmptyPassword
                ? "Blank password (SMB blocked)"
                : "Ready to import";

        public bool IsSelected
        {
            get => _isSelected;
            set
            {
                if (_isSelected != value)
                {
                    _isSelected = value;
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
                }
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
    }

    public sealed class SessionFileDetailRow
    {
        public string FilePath { get; init; } = string.Empty;
        public string AccessLabel { get; init; } = "Read";
        public string DurationLabel { get; init; } = "-";
        public int HandleCount { get; init; } = 1;
        public string StateLabel { get; init; } = "OPEN";
        public SolidColorBrush StateBg { get; init; } = new(System.Windows.Media.Color.FromRgb(22, 78, 99));
        public SolidColorBrush StateFg { get; init; } = new(System.Windows.Media.Color.FromRgb(103, 232, 249));
        public string TooltipText { get; init; } = string.Empty;
        public SolidColorBrush AccessBg { get; init; } = new(System.Windows.Media.Color.FromRgb(6, 78, 59));
        public SolidColorBrush AccessFg { get; init; } = new(System.Windows.Media.Color.FromRgb(110, 231, 183));
    }

    public sealed class OpenFileRow
    {
        public string Key { get; init; } = string.Empty;
        public string Username { get; init; } = string.Empty;
        public string MachineName { get; init; } = string.Empty;
        public string ClientEndPoint { get; init; } = string.Empty;
        public string ShareName { get; init; } = string.Empty;
        public string DisplayPath { get; init; } = string.Empty;
        public string RelativePath { get; init; } = string.Empty;
        public string Access { get; init; } = "Read";
        public int HandleCount { get; init; }
        public bool IsOpen { get; init; }
        public string StateLabel => IsOpen ? "OPEN" : "RECENT";
        public DateTimeOffset FirstOpenedUtc { get; init; }
        public DateTimeOffset LastAccessedUtc { get; init; }
        public string OpenSinceLabel => FirstOpenedUtc.ToLocalTime().ToString("HH:mm:ss");
        public string LastActivityLabel => LastAccessedUtc.ToLocalTime().ToString("HH:mm:ss");
    }

    private readonly PipeControlClient _pipe = new();
    private readonly GitHubUpdaterService _updater = new();
    private readonly DispatcherTimer _pollTimer;
    private readonly DispatcherTimer _layoutSaveTimer;
    private readonly Dictionary<string, List<ColumnWidthPref>> _defaultGridWidths = new(StringComparer.Ordinal);
    private bool _layoutReady;
    private WindowState _preferredWindowState = WindowState.Normal;

    private WinForms.NotifyIcon? _trayIcon;
    private bool _allowExit;
    private bool _trayHintShown;

    private AppConfig _config = new();
    private ServerStatusDto? _lastStatus;
    private UpdateCheckResult? _pendingUpdate;
    private bool _isServerRunning;
    private bool _configLoaded;
    private bool _isLoadingConfig;
    private bool _isSavingConfig;
    private string _selectedHostAddress = Environment.MachineName;
    private string _selectedDashboardShare = string.Empty;
    private UIElement? _currentPage;

    // Modal state
    private int _editingShareIndex = -1;
    private string? _editingShareOriginalName;
    private int _editingUserIndex = -1;
    private UserConfig? _editingUserOriginal;
    private int _editingGroupIndex = -1;
    private string? _editingGroupOriginalName;
    private TaskCompletionSource<bool>? _alertTcs;
    private TaskCompletionSource<string?>? _backupPassTcs;
    private bool _backupPassRequireConfirm;

    private readonly ObservableCollection<ActiveSessionDto> _sessions = new();
    private readonly ObservableCollection<OpenFileRow> _openFiles = new();
    private readonly ObservableCollection<ShareConfig> _shares = new();
    private readonly ObservableCollection<UserConfig> _users = new();
    private readonly ObservableCollection<GroupConfig> _groups = new();
    private readonly ObservableCollection<GroupMemberRow> _groupMemberRows = new();
    private readonly ObservableCollection<ImportWindowsUserRow> _importWindowsRows = new();
    private readonly ObservableCollection<ShareUserPermissionRow> _sharePermissionRows = new();
    private bool _importFromSetup;
    private readonly ObservableCollection<SessionFileDetailRow> _sessionDetailFiles = new();
    private readonly ObservableCollection<AutoBannedIpDto> _autoBannedIps = new();
    private readonly HashSet<string> _notifiedAutoBans = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<EndpointOption> _endpointOptions = new();
    private string? _inspectedSessionEndPoint;
    private ActiveSessionDto? _inspectedSessionSnapshot;
    private const int MaxChartSamples = 600;
    private readonly List<(double ReadBps, double WriteBps)> _throughputHistory = new(MaxChartSamples);
    private List<string> _rawLogLines = new();
    private string _lastRenderedLogs = string.Empty;

    public MainWindow()
    {
        InitializeComponent();

        _currentPage = PageDashboard;
        AboutVersionText.Text = AppVersion;
        LogsFromDate.SelectedDate = DateTime.Today;
        LogsToDate.SelectedDate = DateTime.Today;
        for (int i = 0; i < MaxChartSamples; i++)
        {
            _throughputHistory.Add((0, 0));
        }

        EnsureDefaultWindowsStartupPreference();
        CaptureDefaultGridWidths();
        RestoreWindowAndGridPreferences();
        UpdateAboutEnvironmentSummary(null);

        SessionsGrid.ItemsSource = _sessions;
        OpenFilesGrid.ItemsSource = _openFiles;
        SharesGrid.ItemsSource = _shares;
        UsersGrid.ItemsSource = _users;
        GroupsGrid.ItemsSource = _groups;
        ModalGroupMembersGrid.ItemsSource = _groupMemberRows;
        ImportWindowsGrid.ItemsSource = _importWindowsRows;
        ModalUserPermGrid.ItemsSource = _sharePermissionRows;
        SessionFilesList.ItemsSource = _sessionDetailFiles;
        AutoBannedIpsList.ItemsSource = _autoBannedIps;

        CollectionViewSource.GetDefaultView(_openFiles).Filter = FilterOpenFileItem;
        CollectionViewSource.GetDefaultView(_shares).Filter = FilterShareItem;
        CollectionViewSource.GetDefaultView(_users).Filter = FilterUserItem;
        CollectionViewSource.GetDefaultView(_groups).Filter = FilterGroupItem;
        CollectionViewSource.GetDefaultView(_importWindowsRows).Filter = FilterImportWinItem;

        PopulateNetworkOptions();
        InitializeSystemTray();

        _layoutSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        _layoutSaveTimer.Tick += (_, _) =>
        {
            _layoutSaveTimer.Stop();
            SaveUiLayoutImmediately();
        };

        SizeChanged += (_, _) => ScheduleUiLayoutSave();
        LocationChanged += (_, _) => ScheduleUiLayoutSave();
        StateChanged += (_, _) =>
        {
            if (WindowState != WindowState.Minimized)
            {
                _preferredWindowState = WindowState;
                ScheduleUiLayoutSave();
            }
        };

        _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _pollTimer.Tick += async (_, _) =>
        {
            await RefreshStatusAsync();
            if (PageLogs.Visibility == Visibility.Visible)
            {
                await RefreshLogsAsync();
            }
        };

        if (App.StartMinimized)
        {
            ShowInTaskbar = false;
            WindowState = WindowState.Minimized;
            Hide();
        }

        Loaded += async (_, _) =>
        {
            AttachGridColumnWidthListeners();
            _layoutReady = true;
            await LoadConfigAsync();
            await RefreshStatusAsync();
            UpdateQuickAccessText();
            _pollTimer.Start();
            _ = CheckUpdateQuietlyAsync();
        };

        Closing += MainWindow_Closing;
    }

    // --- Centered In-Window Dialog & Passphrase Helpers ---
    private Task ShowInfoAsync(string title, string message) =>
        ShowOverlayAlertAsync(title, message, isConfirm: false, okLabel: "OK");

    private Task<bool> ShowConfirmAsync(string title, string message, string yesLabel = "Yes", string noLabel = "Cancel") =>
        ShowOverlayAlertAsync(title, message, isConfirm: true, okLabel: yesLabel, cancelLabel: noLabel);

    private Task<bool> ShowOverlayAlertAsync(string title, string message, bool isConfirm, string okLabel = "OK", string cancelLabel = "Cancel")
    {
        _alertTcs?.TrySetResult(false);
        _alertTcs = new TaskCompletionSource<bool>();

        AlertTitleText.Text = title;
        AlertMessageText.Text = message;
        AlertOkBtn.Content = okLabel;
        AlertCancelBtn.Content = cancelLabel;
        AlertCancelBtn.Visibility = isConfirm ? Visibility.Visible : Visibility.Collapsed;
        AlertOverlay.Visibility = Visibility.Visible;

        return _alertTcs.Task;
    }

    private void AlertOkBtn_Click(object sender, RoutedEventArgs e)
    {
        AlertOverlay.Visibility = Visibility.Collapsed;
        _alertTcs?.TrySetResult(true);
    }

    private void AlertCancelBtn_Click(object sender, RoutedEventArgs e)
    {
        AlertOverlay.Visibility = Visibility.Collapsed;
        _alertTcs?.TrySetResult(false);
    }

    private Task<string?> PromptBackupPassphraseAsync(string title, string subtitle, bool requireConfirm, string okLabel)
    {
        _backupPassTcs?.TrySetResult(null);
        _backupPassTcs = new TaskCompletionSource<string?>();
        _backupPassRequireConfirm = requireConfirm;

        BackupPassphraseTitle.Text = title;
        BackupPassphraseSubtitle.Text = subtitle;
        BackupPassphraseBox.Clear();
        BackupPassphraseConfirmBox.Clear();
        BackupPassphraseConfirmPanel.Visibility = requireConfirm ? Visibility.Visible : Visibility.Collapsed;
        BackupPassphraseOkBtn.Content = okLabel;
        BackupPassphraseOverlay.Visibility = Visibility.Visible;
        BackupPassphraseBox.Focus();

        return _backupPassTcs.Task;
    }

    private async void BackupPassphraseOkBtn_Click(object sender, RoutedEventArgs e)
    {
        var pass = BackupPassphraseBox.Password;
        if (string.IsNullOrWhiteSpace(pass) || pass.Length < 4)
        {
            await ShowInfoAsync("Passphrase Too Short", "Enter a passphrase of at least 4 characters.");
            return;
        }

        if (_backupPassRequireConfirm && pass != BackupPassphraseConfirmBox.Password)
        {
            await ShowInfoAsync("Mismatch", "Passphrases do not match.");
            return;
        }

        BackupPassphraseBox.Clear();
        BackupPassphraseConfirmBox.Clear();
        BackupPassphraseOverlay.Visibility = Visibility.Collapsed;
        _backupPassTcs?.TrySetResult(pass);
    }

    private void BackupPassphraseCancelBtn_Click(object sender, RoutedEventArgs e)
    {
        BackupPassphraseBox.Clear();
        BackupPassphraseConfirmBox.Clear();
        BackupPassphraseOverlay.Visibility = Visibility.Collapsed;
        _backupPassTcs?.TrySetResult(null);
    }

    // --- System Tray ---
    private void InitializeSystemTray()
    {
        Icon? appIcon = null;
        var icoPath = Path.Combine(AppContext.BaseDirectory, "Assets", "OpenSMB.ico");
        if (File.Exists(icoPath))
        {
            appIcon = new Icon(icoPath);
        }
        else if (!string.IsNullOrEmpty(Environment.ProcessPath))
        {
            appIcon = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath);
        }

        _trayIcon = new WinForms.NotifyIcon
        {
            Icon = appIcon ?? SystemIcons.Application,
            Text = "OpenSMB — Local Network File Sharing",
            Visible = true
        };

        var menu = new WinForms.ContextMenuStrip();
        var openItem = new WinForms.ToolStripMenuItem("Open OpenSMB Dashboard") { Font = new Font("Segoe UI", 9f, System.Drawing.FontStyle.Bold) };
        openItem.Click += (_, _) => RestoreFromTray();

        var toggleServerItem = new WinForms.ToolStripMenuItem("Start / Stop Server");
        toggleServerItem.Click += async (_, _) => await Dispatcher.InvokeAsync(async () =>
        {
            var cmd = _isServerRunning ? PipeCommands.StopServer : PipeCommands.StartServer;
            await _pipe.SendCommandAsync(cmd);
            await RefreshStatusAsync();
        });

        var copyIpItem = new WinForms.ToolStripMenuItem($"Copy Host ({_selectedHostAddress})");
        copyIpItem.Click += (_, _) => Dispatcher.Invoke(() => Wpf.Clipboard.SetText(_selectedHostAddress));

        var exitItem = new WinForms.ToolStripMenuItem("Exit Dashboard");
        exitItem.Click += (_, _) => Dispatcher.Invoke(() =>
        {
            _allowExit = true;
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            Close();
        });

        menu.Items.Add(openItem);
        menu.Items.Add(toggleServerItem);
        menu.Items.Add(copyIpItem);
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add(exitItem);

        _trayIcon.ContextMenuStrip = menu;
        _trayIcon.DoubleClick += (_, _) => RestoreFromTray();
    }

    public void RestoreFromTray()
    {
        Dispatcher.Invoke(() =>
        {
            ShowInTaskbar = true;
            Show();
            WindowState = _preferredWindowState == WindowState.Maximized ? WindowState.Maximized : WindowState.Normal;
            Activate();
            Topmost = true;
            Topmost = false;
        });
    }

    private void MainWindow_Closing(object? sender, CancelEventArgs e)
    {
        _layoutSaveTimer.Stop();
        SaveUiLayoutImmediately();

        if (!_allowExit)
        {
            e.Cancel = true;
            Hide();
            if (!_trayHintShown && _trayIcon is not null)
            {
                _trayHintShown = true;
                _trayIcon.ShowBalloonTip(
                    2500,
                    "OpenSMB is still running",
                    "Minimized to System Tray. Double-click the OpenSMB icon anytime to reopen.",
                    WinForms.ToolTipIcon.Info);
            }
        }
        else
        {
            _pollTimer.Stop();
            _trayIcon?.Dispose();
        }
    }

    // --- Network & Share Selection ---
    private void PopulateNetworkOptions()
    {
        _endpointOptions.Clear();
        var rankedIps = DetectRankedLanIps();

        foreach (var (ip, adapterName, _) in rankedIps)
        {
            _endpointOptions.Add(new EndpointOption { Address = ip, Label = $"{ip} ({adapterName})" });
        }

        _endpointOptions.Add(new EndpointOption
        {
            Address = Environment.MachineName,
            Label = $"{Environment.MachineName} (Computer Name)"
        });

        HostEndpointCombo.ItemsSource = null;
        HostEndpointCombo.ItemsSource = _endpointOptions;
        if (_endpointOptions.Count > 0)
        {
            HostEndpointCombo.SelectedIndex = 0;
            _selectedHostAddress = _endpointOptions[0].Address;
        }

        var bindItems = new List<EndpointOption>
        {
            new() { Address = "0.0.0.0", Label = "0.0.0.0 (All Network Interfaces)" }
        };
        foreach (var (ip, adapterName, _) in rankedIps)
        {
            bindItems.Add(new EndpointOption { Address = ip, Label = $"{ip} ({adapterName})" });
        }

        BindAddressCombo.ItemsSource = bindItems;
        BindAddressCombo.SelectedValuePath = nameof(EndpointOption.Address);
    }

    private void PopulateDashboardShares()
    {
        var enabledNames = _shares
            .Where(s => s.IsEnabled && !string.IsNullOrWhiteSpace(s.Name))
            .Select(s => s.Name.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var previous = _selectedDashboardShare;
        DashboardShareCombo.ItemsSource = enabledNames;
        DashboardShareCombo.IsEnabled = enabledNames.Count > 0;

        if (enabledNames.Count == 0)
        {
            _selectedDashboardShare = string.Empty;
            DashboardShareCombo.SelectedIndex = -1;
        }
        else if (!string.IsNullOrEmpty(previous) && enabledNames.Contains(previous, StringComparer.OrdinalIgnoreCase))
        {
            var match = enabledNames.First(n => string.Equals(n, previous, StringComparison.OrdinalIgnoreCase));
            _selectedDashboardShare = match;
            DashboardShareCombo.SelectedItem = match;
        }
        else
        {
            _selectedDashboardShare = enabledNames[0];
            DashboardShareCombo.SelectedIndex = 0;
        }
    }

    private static List<(string Ip, string Name, int Priority)> DetectRankedLanIps()
    {
        var results = new List<(string Ip, string Name, int Priority)>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up ||
                    ni.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                {
                    continue;
                }

                string desc = (ni.Name + " " + ni.Description).ToLowerInvariant();
                bool isVirtual =
                    desc.Contains("hyper-v") ||
                    desc.Contains("wsl") ||
                    desc.Contains("vethernet") ||
                    desc.Contains("virtualbox") ||
                    desc.Contains("vmware") ||
                    desc.Contains("docker") ||
                    desc.Contains("tailscale") ||
                    desc.Contains("wireguard") ||
                    desc.Contains("vpn") ||
                    desc.Contains("loopback");

                int priority = isVirtual ? 3 :
                    ni.NetworkInterfaceType == NetworkInterfaceType.Ethernet ? 0 :
                    ni.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 ? 1 : 2;

                foreach (var addr in ni.GetIPProperties().UnicastAddresses)
                {
                    if (addr.Address.AddressFamily == AddressFamily.InterNetwork &&
                        !IPAddress.IsLoopback(addr.Address))
                    {
                        var ip = addr.Address.ToString();
                        if (!ip.StartsWith("169.254."))
                        {
                            results.Add((ip, ni.Name, priority));
                        }
                    }
                }
            }
        }
        catch { }

        return results
            .OrderBy(x => x.Priority)
            .ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private void HostEndpointCombo_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (HostEndpointCombo.SelectedItem is EndpointOption opt)
        {
            _selectedHostAddress = opt.Address;
            UpdateQuickAccessText();
        }
    }

    private void DashboardShareCombo_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (DashboardShareCombo.SelectedItem is string shareName)
        {
            _selectedDashboardShare = shareName;
            UpdateQuickAccessText();
        }
    }

    private string GetSampleUsername() =>
        _users.FirstOrDefault(u => u.IsEnabled)?.Username
        ?? _users.FirstOrDefault()?.Username
        ?? "<username>";

    private void UpdateQuickAccessText()
    {
        var activeShare = !string.IsNullOrWhiteSpace(_selectedDashboardShare)
            ? _selectedDashboardShare
            : _shares.FirstOrDefault(s => s.IsEnabled)?.Name;
        var sampleUser = GetSampleUsername();

        if (string.IsNullOrWhiteSpace(activeShare))
        {
            HostLanBannerText.Text = $@"\\{_selectedHostAddress}  (Add a shared folder first)";
            ClientGuideText.Text =
                $"No active shared folders yet.\n" +
                $"Go to 'Shared Folders' to pick a folder, then open it from another PC using:\n" +
                $"  \\\\{_selectedHostAddress}\\<ShareName>";
        }
        else
        {
            HostLanBannerText.Text = $@"\\{_selectedHostAddress}\{activeShare}";
            ClientGuideText.Text =
                $"Open in Windows File Explorer:\n  \\\\{_selectedHostAddress}\\{activeShare}\n\n" +
                $"Map as a Network Drive (Command Prompt / PowerShell):\n  net use Z: \\\\{_selectedHostAddress}\\{activeShare} /user:{sampleUser} <password> /persistent:yes";
        }
    }

    // --- Smooth Navigation ---
    private void ShowPage(UIElement activePage, Wpf.Controls.Button activeBtn)
    {
        if (ReferenceEquals(_currentPage, activePage)) return;

        PageDashboard.Visibility = Visibility.Collapsed;
        PageSessions.Visibility = Visibility.Collapsed;
        PageOpenFiles.Visibility = Visibility.Collapsed;
        PageShares.Visibility = Visibility.Collapsed;
        PageUsers.Visibility = Visibility.Collapsed;
        PageGroups.Visibility = Visibility.Collapsed;
        PageSettings.Visibility = Visibility.Collapsed;
        PageLogs.Visibility = Visibility.Collapsed;
        PageAbout.Visibility = Visibility.Collapsed;

        activePage.Opacity = 0;
        activePage.Visibility = Visibility.Visible;
        _currentPage = activePage;

        var fade = new DoubleAnimation(0.25, 1.0, TimeSpan.FromMilliseconds(140))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        activePage.BeginAnimation(OpacityProperty, fade);

        foreach (var btn in new[] { NavDashboardBtn, NavSessionsBtn, NavOpenFilesBtn, NavSharesBtn, NavUsersBtn, NavGroupsBtn, NavSettingsBtn, NavLogsBtn, NavAboutBtn })
        {
            btn.Tag = null;
        }

        activeBtn.Tag = "Active";
    }

    private void NavDashboardBtn_Click(object sender, RoutedEventArgs e) => ShowPage(PageDashboard, NavDashboardBtn);
    private async void NavSessionsBtn_Click(object sender, RoutedEventArgs e)
    {
        ShowPage(PageSessions, NavSessionsBtn);
        await RefreshStatusAsync();
    }
    private async void NavOpenFilesBtn_Click(object sender, RoutedEventArgs e)
    {
        ShowPage(PageOpenFiles, NavOpenFilesBtn);
        await RefreshStatusAsync();
    }
    private async void NavSharesBtn_Click(object sender, RoutedEventArgs e)
    {
        ShowPage(PageShares, NavSharesBtn);
        if (!_configLoaded) await LoadConfigAsync();
        else CollectionViewSource.GetDefaultView(_shares)?.Refresh();
    }
    private async void NavUsersBtn_Click(object sender, RoutedEventArgs e)
    {
        ShowPage(PageUsers, NavUsersBtn);
        if (!_configLoaded) await LoadConfigAsync();
    }
    private async void NavGroupsBtn_Click(object sender, RoutedEventArgs e)
    {
        ShowPage(PageGroups, NavGroupsBtn);
        if (!_configLoaded) await LoadConfigAsync();
        else CollectionViewSource.GetDefaultView(_groups)?.Refresh();
    }
    private async void NavSettingsBtn_Click(object sender, RoutedEventArgs e)
    {
        ShowPage(PageSettings, NavSettingsBtn);
        if (!_configLoaded) await LoadConfigAsync();
    }
    private async void NavLogsBtn_Click(object sender, RoutedEventArgs e)
    {
        ShowPage(PageLogs, NavLogsBtn);
        await RefreshLogsAsync();
    }
    private void NavAboutBtn_Click(object sender, RoutedEventArgs e)
    {
        UpdateAboutEnvironmentSummary(_lastStatus);
        ShowPage(PageAbout, NavAboutBtn);
    }

    private void SidebarStatus_Click(object sender, MouseButtonEventArgs e) => ShowPage(PageSettings, NavSettingsBtn);
    private async void KpiSessions_Click(object sender, MouseButtonEventArgs e)
    {
        ShowPage(PageSessions, NavSessionsBtn);
        await RefreshStatusAsync();
    }
    private void KpiShares_Click(object sender, MouseButtonEventArgs e) => ShowPage(PageShares, NavSharesBtn);
    private void KpiUsers_Click(object sender, MouseButtonEventArgs e) => ShowPage(PageUsers, NavUsersBtn);
    private void KpiPort445_Click(object sender, MouseButtonEventArgs e) => ShowPage(PageSettings, NavSettingsBtn);

    // --- IPC Data ---
    private async Task LoadConfigAsync()
    {
        if (_isLoadingConfig) return;
        _isLoadingConfig = true;
        try
        {
            var (ok, cfg, _) = await _pipe.GetConfigAsync();
            if (!ok || cfg is null)
            {
                _configLoaded = false;
                return;
            }

            _config = cfg;
            _shares.Clear();
            foreach (var s in _config.Shares) _shares.Add(s);

            _users.Clear();
            foreach (var u in _config.Users) _users.Add(u);

            _groups.Clear();
            foreach (var g in _config.Groups ?? new List<GroupConfig>()) _groups.Add(g);

            CollectionViewSource.GetDefaultView(_shares)?.Refresh();
            CollectionViewSource.GetDefaultView(_users)?.Refresh();
            CollectionViewSource.GetDefaultView(_groups)?.Refresh();

            PopulateSettingsControls(_config.Server);
            PopulateDashboardShares();
            UpdateQuickAccessText();
            _configLoaded = true;
        }
        finally
        {
            _isLoadingConfig = false;
        }
    }

    private void PopulateSettingsControls(ServerSettings s)
    {
        BindAddressCombo.SelectedValue = s.BindAddress;
        if (BindAddressCombo.SelectedIndex < 0 && BindAddressCombo.Items.Count > 0)
        {
            BindAddressCombo.SelectedIndex = 0;
        }

        SettingSmb3Check.IsChecked = s.EnableSmb3;
        SettingSmb2Check.IsChecked = s.EnableSmb2;
        SettingSmb1Check.IsChecked = s.EnableSmb1;
        SettingAutoFreePortCheck.IsChecked = s.AutoFreePort445;

        SettingIdleTimeoutCombo.SelectedValue = s.IdleTimeoutMinutes.ToString();
        if (SettingIdleTimeoutCombo.SelectedIndex < 0) SettingIdleTimeoutCombo.SelectedIndex = 0;

        SelectDoubleComboItem(SettingMaxReadCombo, s.MaxReadMbPerSec);
        SelectDoubleComboItem(SettingMaxWriteCombo, s.MaxWriteMbPerSec);

        SettingMinFreeDiskCombo.SelectedValue = s.MinFreeDiskGb.ToString();
        if (SettingMinFreeDiskCombo.SelectedIndex < 0) SettingMinFreeDiskCombo.SelectedIndex = 0;

        EnableAutoBanCheck.IsChecked = s.EnableAutoBan;
        AutoBanMaxAttemptsCombo.SelectedValue = s.AutoBanMaxAttempts.ToString();
        if (AutoBanMaxAttemptsCombo.SelectedIndex < 0) AutoBanMaxAttemptsCombo.SelectedIndex = 1;
        AutoBanDurationCombo.SelectedValue = s.AutoBanDurationMinutes.ToString();
        if (AutoBanDurationCombo.SelectedIndex < 0) AutoBanDurationCombo.SelectedIndex = 1;

        EnableIpFilterCheck.IsChecked = s.EnableIpFilter;
        AllowedIpRulesBox.Text = string.Join(Environment.NewLine, s.AllowedIpRules ?? new List<string>());
        BlockedIpRulesBox.Text = string.Join(Environment.NewLine, s.BlockedIpRules ?? new List<string>());
        SettingStartWithWindowsCheck.IsChecked = IsWindowsStartupEnabled();
    }

    private static void SelectDoubleComboItem(System.Windows.Controls.ComboBox combo, double value)
    {
        combo.SelectedValue = ((int)Math.Round(value)).ToString();
        if (combo.SelectedIndex < 0) combo.SelectedIndex = 0;
    }

    private async Task RefreshStatusAsync()
    {
        var (ok, status, msg) = await _pipe.GetStatusAsync();
        if (!ok || status is null)
        {
            _isServerRunning = false;
            _configLoaded = false;
            _lastStatus = null;
            SetStatusIndicator("SERVICE OFFLINE", "#EF4444", "#FCA5A5");
            StartStopBtn.Content = "Start Server";
            KpiPort445.Text = "Service offline";
            RebootBanner.Visibility = Visibility.Collapsed;
            AutoBanAlertBanner.Visibility = Visibility.Collapsed;
            AutoBanListSection.Visibility = Visibility.Collapsed;
            _autoBannedIps.Clear();
            _openFiles.Clear();
            NavOpenFilesLabel.Text = "Open Files";
            OpenFilesEmptyText.Visibility = Visibility.Visible;
            SetupOverlay.Visibility = Visibility.Collapsed;
            ToolsPortDetailText.Text = msg;
            UseOpenSmbPortBtn.IsEnabled = false;
            RestoreWinSharingBtn.IsEnabled = false;
            UseOpenSmbPortBtn.Content = "Use OpenSMB on Port 445";
            RecordThroughputSample(0, 0);
            RenderThroughputChart();
            UpdateAboutEnvironmentSummary(null);
            return;
        }

        _lastStatus = status;
        _isServerRunning = status.IsRunning;

        if (!_configLoaded ||
            (!_isSavingConfig && (_shares.Count != status.ShareCount || _users.Count != status.UserCount)))
        {
            await LoadConfigAsync();
        }

        if (_isServerRunning)
        {
            SetStatusIndicator($"RUNNING :{status.Port}", "#10B981", "#6EE7B7");
            StartStopBtn.Content = "Stop Server";
            StartStopBtn.Background = (SolidColorBrush)new BrushConverter().ConvertFromString("#B91C1C")!;
        }
        else
        {
            SetStatusIndicator(status.NeedsInitialSetup ? "SETUP REQUIRED" : "STOPPED", "#F59E0B", "#FDE68A");
            StartStopBtn.Content = "Start Server";
            StartStopBtn.Background = (SolidColorBrush)FindResource("AccentBlue");
        }

        SetupOverlay.Visibility = status.NeedsInitialSetup ? Visibility.Visible : Visibility.Collapsed;
        RebootBanner.Visibility = status.Port445.RequiresRebootToFreePort ? Visibility.Visible : Visibility.Collapsed;

        KpiSessions.Text = status.ActiveSessions.Count.ToString();
        NavSessionsLabel.Text = status.ActiveSessions.Count > 0
            ? $"Sessions ({status.ActiveSessions.Count})"
            : "Sessions";
        KpiShares.Text = status.ShareCount.ToString();
        KpiUsers.Text = status.UserCount.ToString();

        KpiReadSpeed.Text = FormatRate(status.ReadBytesPerSec);
        KpiWriteSpeed.Text = FormatRate(status.WriteBytesPerSec);
        KpiTotalRead.Text = FormatBytes(status.TotalBytesRead);
        KpiTotalWritten.Text = FormatBytes(status.TotalBytesWritten);

        RecordThroughputSample(status.ReadBytesPerSec, status.WriteBytesPerSec);
        RenderThroughputChart();

        var p445 = status.Port445;
        var p445Text = p445.IsPortBusy
            ? $"Active ({p445.OwningProcessName}) | Windows Sharing: {p445.LanmanServerStatus}"
            : $"Free | Windows Sharing: {p445.LanmanServerStatus}";
        KpiPort445.Text = p445Text;
        ToolsPortDetailText.Text = $"Port {status.Port}: {p445Text}";

        // Exact rule:
        // - Use OpenSMB on Port 445 is enabled ONLY when Windows occupies Port 445.
        // - Restore Built-in Windows Sharing is enabled ONLY when Windows is NOT occupying Port 445.
        bool windowsOccupying445 = !p445.IsOwnedByOpenSmb &&
            ((p445.IsPortBusy && p445.OwningPid == 4) ||
             string.Equals(p445.LanmanServerStatus, "Running", StringComparison.OrdinalIgnoreCase));

        UseOpenSmbPortBtn.IsEnabled = windowsOccupying445;
        UseOpenSmbPortBtn.Content = p445.IsOwnedByOpenSmb && status.IsRunning
            ? "OpenSMB Active on Port 445"
            : "Use OpenSMB on Port 445";
        UseOpenSmbPortBtn.ToolTip = windowsOccupying445
            ? "Windows built-in sharing is using Port 445. Click to switch to OpenSMB."
            : "Port 445 is not currently occupied by Windows.";

        RestoreWinSharingBtn.IsEnabled = !windowsOccupying445;
        RestoreWinSharingBtn.ToolTip = !windowsOccupying445
            ? "Re-enable built-in Windows file sharing on Port 445."
            : "Built-in Windows file sharing is already active.";

        SyncSessionsFlickerFree(status.ActiveSessions);
        SyncOpenFilesFlickerFree(status.ActiveSessions);
        SyncAutoBanUi(status.AutoBannedIps ?? new List<AutoBannedIpDto>());
        RefreshOpenSessionDetailsOverlay();
        UpdateAboutEnvironmentSummary(status);

        if (_trayIcon is not null)
        {
            _trayIcon.Text = _isServerRunning
                ? $"OpenSMB — Running ({status.ActiveSessions.Count} connected)"
                : "OpenSMB — Stopped";
        }
    }

    private void UpdateAboutEnvironmentSummary(ServerStatusDto? status)
    {
        bool hasGlobalRuntime = GitHubUpdaterService.HasGlobalDotNet8DesktopRuntime();
        AboutUpdateModePill.Text = hasGlobalRuntime ? "Slim Updates (3.2 MB)" : "Standalone Updates";

        var serviceState = status is null ? "Offline" : (status.IsRunning ? "Running (Port 445)" : "Stopped");
        var dataPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "OpenSMB");

        AboutSystemSummaryText.Text =
            $"Computer Name: {Environment.MachineName}\n" +
            $"Service Status: {serviceState}\n" +
            $"Shared Folders: {_shares.Count(s => s.IsEnabled)} active / {_shares.Count} total\n" +
            $"User Accounts: {_users.Count(u => u.IsEnabled)} active / {_users.Count} total\n" +
            $"Groups: {_groups.Count} team(s)\n" +
            $"Global .NET 8 Runtime: {(hasGlobalRuntime ? "Detected (x64)" : "Bundled Mode")}\n" +
            $"Data Folder: {dataPath}";
    }

    private void SyncSessionsFlickerFree(List<ActiveSessionDto> latest)
    {
        if (_sessions.Count == latest.Count)
        {
            bool identical = true;
            for (int i = 0; i < latest.Count; i++)
            {
                var a = _sessions[i];
                var b = latest[i];
                if (a.ClientEndPoint != b.ClientEndPoint ||
                    a.Username != b.Username ||
                    a.MachineName != b.MachineName ||
                    a.OpenFileCount != b.OpenFileCount ||
                    a.Dialect != b.Dialect ||
                    !a.OpenFiles.SequenceEqual(b.OpenFiles) ||
                    a.RecentFiles.Count != b.RecentFiles.Count ||
                    !a.RecentFiles.Select(r => (r.Path, r.Access, r.HandleCount, r.IsOpen, r.LastAccessedUtc))
                        .SequenceEqual(b.RecentFiles.Select(r => (r.Path, r.Access, r.HandleCount, r.IsOpen, r.LastAccessedUtc))))
                {
                    identical = false;
                    break;
                }
            }

            if (identical) return;
        }

        var selectedEps = SessionsGrid.SelectedItems
            .OfType<ActiveSessionDto>()
            .Select(s => s.ClientEndPoint)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        _sessions.Clear();
        foreach (var s in latest)
        {
            _sessions.Add(s);
        }

        if (selectedEps.Count > 0)
        {
            foreach (var match in _sessions.Where(s => selectedEps.Contains(s.ClientEndPoint)))
            {
                SessionsGrid.SelectedItems.Add(match);
            }
        }
    }

    // --- Open Files live monitoring ---
    // Built from the same per-second status poll as Sessions: the service already
    // tracks open handles per session (RecentFiles with IsOpen), so no extra IPC
    // is needed. Rows are flattened across all connected users.
    private void SyncOpenFilesFlickerFree(List<ActiveSessionDto> sessions)
    {
        bool includeClosed = OpenFilesIncludeClosedCheck.IsChecked == true;
        var latest = BuildOpenFileRows(sessions, includeClosed);

        int openCount = latest.Count(r => r.IsOpen);
        NavOpenFilesLabel.Text = openCount > 0 ? $"Open Files ({openCount})" : "Open Files";
        OpenFilesEmptyText.Visibility = latest.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        if (_openFiles.Count == latest.Count)
        {
            bool identical = true;
            for (int i = 0; i < latest.Count; i++)
            {
                var a = _openFiles[i];
                var b = latest[i];
                if (a.Key != b.Key ||
                    a.Access != b.Access ||
                    a.HandleCount != b.HandleCount ||
                    a.IsOpen != b.IsOpen ||
                    a.FirstOpenedUtc != b.FirstOpenedUtc ||
                    a.LastAccessedUtc != b.LastAccessedUtc)
                {
                    identical = false;
                    break;
                }
            }

            if (identical) return;
        }

        var selectedKeys = OpenFilesGrid.SelectedItems
            .OfType<OpenFileRow>()
            .Select(r => r.Key)
            .ToHashSet(StringComparer.Ordinal);

        _openFiles.Clear();
        foreach (var row in latest)
        {
            _openFiles.Add(row);
        }

        if (selectedKeys.Count > 0)
        {
            foreach (var match in _openFiles.Where(r => selectedKeys.Contains(r.Key)))
            {
                OpenFilesGrid.SelectedItems.Add(match);
            }
        }
    }

    private static List<OpenFileRow> BuildOpenFileRows(List<ActiveSessionDto> sessions, bool includeClosed)
    {
        var rows = new List<OpenFileRow>();
        foreach (var session in sessions)
        {
            foreach (var entry in session.RecentFiles)
            {
                if (!entry.IsOpen && !includeClosed)
                {
                    continue;
                }

                var (shareName, relativePath) = SplitSharePath(entry.Path);
                rows.Add(new OpenFileRow
                {
                    Key = $"{session.ClientEndPoint}|{entry.Path.ToUpperInvariant()}|{entry.Access.ToUpperInvariant()}",
                    Username = session.Username,
                    MachineName = session.MachineName,
                    ClientEndPoint = session.ClientEndPoint,
                    ShareName = shareName,
                    DisplayPath = entry.Path,
                    RelativePath = relativePath,
                    Access = entry.Access,
                    HandleCount = entry.HandleCount,
                    IsOpen = entry.IsOpen,
                    FirstOpenedUtc = entry.FirstOpenedUtc,
                    LastAccessedUtc = entry.LastAccessedUtc
                });
            }
        }

        return rows
            .OrderByDescending(r => r.IsOpen)
            .ThenBy(r => r.Username, StringComparer.OrdinalIgnoreCase)
            .ThenBy(r => r.DisplayPath, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static (string ShareName, string RelativePath) SplitSharePath(string displayPath)
    {
        // Display paths look like "\ShareName\folder\file.txt" (or "\ShareName" at the root).
        var trimmed = (displayPath ?? string.Empty).TrimStart('\\', '/');
        int separator = trimmed.IndexOf('\\');
        if (separator < 0)
        {
            return (trimmed, "\\");
        }

        return (trimmed[..separator], "\\" + trimmed[(separator + 1)..]);
    }

    private void OpenFilesIncludeClosedCheck_Click(object sender, RoutedEventArgs e)
    {
        if (_lastStatus is not null)
        {
            SyncOpenFilesFlickerFree(_lastStatus.ActiveSessions);
        }
    }

    private void CopyOpenFilePathBtn_Click(object sender, RoutedEventArgs e)
    {
        if (OpenFilesGrid.SelectedItem is OpenFileRow row)
        {
            Wpf.Clipboard.SetText($@"\\{_selectedHostAddress}{row.DisplayPath}");
        }
    }

    private async void DisconnectOpenFileDeviceBtn_Click(object sender, RoutedEventArgs e)
    {
        var endpoints = OpenFilesGrid.SelectedItems
            .OfType<OpenFileRow>()
            .Select(r => r.ClientEndPoint)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (endpoints.Count == 0)
        {
            return;
        }

        var targets = _sessions
            .Where(s => endpoints.Contains(s.ClientEndPoint))
            .ToList();
        if (targets.Count > 0)
        {
            await DisconnectSessionsAsync(targets);
        }
    }

    private void SyncAutoBanUi(List<AutoBannedIpDto> activeBans)
    {
        _autoBannedIps.Clear();
        foreach (var ban in activeBans)
        {
            _autoBannedIps.Add(ban);
        }

        if (_autoBannedIps.Count > 0)
        {
            AutoBanAlertBanner.Visibility = Visibility.Visible;
            AutoBanListSection.Visibility = Visibility.Visible;
            AutoBanBannerText.Text = _autoBannedIps.Count == 1
                ? $"IP {_autoBannedIps[0].IpAddress} was temporarily auto-banned ({_autoBannedIps[0].RemainingLabel} left) after {_autoBannedIps[0].FailedAttempts} failed logins."
                : $"{_autoBannedIps.Count} IPs are temporarily auto-banned after repeated failed logins.";

            var activeSet = _autoBannedIps.Select(b => b.IpAddress).ToHashSet(StringComparer.OrdinalIgnoreCase);
            _notifiedAutoBans.RemoveWhere(ip => !activeSet.Contains(ip));

            foreach (var ban in _autoBannedIps)
            {
                if (_notifiedAutoBans.Add(ban.IpAddress) && _trayIcon is not null)
                {
                    _trayIcon.ShowBalloonTip(
                        3500,
                        "OpenSMB Brute-Force Shield",
                        $"Auto-banned {ban.IpAddress} for {ban.RemainingLabel} after {ban.FailedAttempts} failed logins.",
                        WinForms.ToolTipIcon.Warning);
                }
            }
        }
        else
        {
            AutoBanAlertBanner.Visibility = Visibility.Collapsed;
            AutoBanListSection.Visibility = Visibility.Collapsed;
            _notifiedAutoBans.Clear();
        }
    }

    private async Task<bool> AutoSaveAndApplyAsync()
    {
        _isSavingConfig = true;
        try
        {
            _config.Shares = _shares.ToList();
            _config.Users = _users.ToList();
            _config.Groups = _groups.ToList();

            var resp = await _pipe.SendCommandAsync(PipeCommands.SaveConfigAndReload, _config);
            if (!resp.Success)
            {
                await ShowInfoAsync("Could Not Apply Changes", resp.Message);
            }

            await LoadConfigAsync();
            await RefreshStatusAsync();
            return resp.Success;
        }
        finally
        {
            _isSavingConfig = false;
        }
    }

    private void SetStatusIndicator(string text, string dotHex, string textHex)
    {
        StatusBadgeText.Text = text;
        StatusDot.Fill = (SolidColorBrush)new BrushConverter().ConvertFromString(dotHex)!;
        StatusBadgeText.Foreground = (SolidColorBrush)new BrushConverter().ConvertFromString(textHex)!;
    }

    // --- Initial Setup ---
    private async void CompleteSetupBtn_Click(object sender, RoutedEventArgs e)
    {
        var username = SetupUsernameBox.Text.Trim();
        var fullName = SetupFullNameBox.Text.Trim();
        var pwd = SetupPasswordBox.Password;
        var confirm = SetupConfirmBox.Password;

        if (string.IsNullOrWhiteSpace(username))
        {
            await ShowInfoAsync("Validation", "Please enter a username.");
            return;
        }

        if (pwd.Length < 6)
        {
            await ShowInfoAsync("Weak Password", "Password must be at least 6 characters long.");
            return;
        }

        if (pwd != confirm)
        {
            await ShowInfoAsync("Validation", "Passwords do not match.");
            return;
        }

        _users.Clear();
        _users.Add(new UserConfig
        {
            Username = username,
            FullName = fullName,
            Password = pwd,
            HasPassword = true,
            IsEnabled = true
        });

        SetupPasswordBox.Clear();
        SetupConfirmBox.Clear();
        SetupFullNameBox.Clear();

        if (await AutoSaveAndApplyAsync())
        {
            var startResp = await _pipe.SendCommandAsync(PipeCommands.StartServer);
            if (!startResp.Success)
            {
                await ShowInfoAsync("Server Start", startResp.Message);
            }
            await RefreshStatusAsync();
        }
    }

    // --- Dashboard & Sessions ---
    private async void StartStopBtn_Click(object sender, RoutedEventArgs e)
    {
        var cmd = _isServerRunning ? PipeCommands.StopServer : PipeCommands.StartServer;
        var resp = await _pipe.SendCommandAsync(cmd);
        if (!resp.Success)
        {
            await ShowInfoAsync("Server Control", resp.Message);
        }
        await RefreshStatusAsync();
    }

    private async void DashCopyDriveCmdBtn_Click(object sender, RoutedEventArgs e)
    {
        var activeShare = !string.IsNullOrWhiteSpace(_selectedDashboardShare)
            ? _selectedDashboardShare
            : (_shares.FirstOrDefault(s => s.IsEnabled)?.Name ?? "<ShareName>");
        Wpf.Clipboard.SetText($@"net use Z: \\{_selectedHostAddress}\{activeShare} /user:{GetSampleUsername()} <password> /persistent:yes");

        DashCopyDriveCmdBtn.Content = "Copied!";
        await Task.Delay(1200);
        DashCopyDriveCmdBtn.Content = "Copy Drive Command";
    }

    private async void CopyLanPathBtn_Click(object sender, RoutedEventArgs e)
    {
        var activeShare = !string.IsNullOrWhiteSpace(_selectedDashboardShare)
            ? _selectedDashboardShare
            : _shares.FirstOrDefault(s => s.IsEnabled)?.Name;
        Wpf.Clipboard.SetText(string.IsNullOrWhiteSpace(activeShare)
            ? $@"\\{_selectedHostAddress}"
            : $@"\\{_selectedHostAddress}\{activeShare}");

        CopyLanPathBtn.Content = "Copied!";
        await Task.Delay(1200);
        CopyLanPathBtn.Content = "Copy Path";
    }

    private void SessionsGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (!IsInsideDataGridRow(e.OriginalSource as DependencyObject)) return;
        if (SessionsGrid.SelectedItem is ActiveSessionDto session)
        {
            OpenSessionDetails(session);
        }
    }

    private void ViewSessionDetailsBtn_Click(object sender, RoutedEventArgs e)
    {
        if (SessionsGrid.SelectedItem is ActiveSessionDto session)
        {
            OpenSessionDetails(session);
        }
    }

    private static bool IsInsideDataGridRow(DependencyObject? current)
    {
        while (current is not null)
        {
            if (current is System.Windows.Controls.DataGridRow) return true;
            current = current is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(current)
                : LogicalTreeHelper.GetParent(current);
        }
        return false;
    }

    private void OpenSessionDetails(ActiveSessionDto session)
    {
        _inspectedSessionEndPoint = session.ClientEndPoint;
        _inspectedSessionSnapshot = session;
        PopulateSessionDetails(session, isConnected: true);
        SessionDetailsOverlay.Visibility = Visibility.Visible;
    }

    private void CloseSessionDetailsBtn_Click(object sender, RoutedEventArgs e)
    {
        SessionDetailsOverlay.Visibility = Visibility.Collapsed;
        _inspectedSessionEndPoint = null;
        _inspectedSessionSnapshot = null;
    }

    private void RefreshOpenSessionDetailsOverlay()
    {
        if (SessionDetailsOverlay.Visibility != Visibility.Visible || string.IsNullOrEmpty(_inspectedSessionEndPoint))
            return;

        var live = _sessions.FirstOrDefault(s => string.Equals(s.ClientEndPoint, _inspectedSessionEndPoint, StringComparison.OrdinalIgnoreCase));
        if (live is not null)
        {
            _inspectedSessionSnapshot = live;
            PopulateSessionDetails(live, isConnected: true);
        }
        else if (_inspectedSessionSnapshot is not null)
        {
            PopulateSessionDetails(_inspectedSessionSnapshot, isConnected: false);
        }
    }

    private void PopulateSessionDetails(ActiveSessionDto session, bool isConnected)
    {
        SessionDetailIpText.Text = session.ClientEndPoint;

        var devicePart = string.IsNullOrWhiteSpace(session.MachineName) ? "Unknown Device" : session.MachineName;
        SessionDetailDeviceUserText.Text = $"{devicePart} • {session.Username}";

        var connectedSpan = DateTime.UtcNow - session.CreationTimeUtc;
        if (connectedSpan < TimeSpan.Zero) connectedSpan = TimeSpan.Zero;
        var ageText = connectedSpan.TotalHours >= 1
            ? $"{(int)connectedSpan.TotalHours}h {connectedSpan.Minutes}m"
            : connectedSpan.TotalMinutes >= 1
                ? $"{connectedSpan.Minutes}m {connectedSpan.Seconds}s"
                : $"{connectedSpan.Seconds}s";
        SessionDetailProtoText.Text = $"{session.Dialect} • {ageText}";

        if (isConnected)
        {
            SessionDetailStatusBadge.Background = (SolidColorBrush)new BrushConverter().ConvertFromString("#064E3B")!;
            SessionDetailStatusDot.Fill = (SolidColorBrush)new BrushConverter().ConvertFromString("#10B981")!;
            SessionDetailStatusText.Foreground = (SolidColorBrush)new BrushConverter().ConvertFromString("#6EE7B7")!;
            SessionDetailStatusText.Text = "CONNECTED";
            SessionDetailDisconnectBtn.IsEnabled = true;
        }
        else
        {
            SessionDetailStatusBadge.Background = (SolidColorBrush)new BrushConverter().ConvertFromString("#7F1D1D")!;
            SessionDetailStatusDot.Fill = (SolidColorBrush)new BrushConverter().ConvertFromString("#EF4444")!;
            SessionDetailStatusText.Foreground = (SolidColorBrush)new BrushConverter().ConvertFromString("#FCA5A5")!;
            SessionDetailStatusText.Text = "DISCONNECTED";
            SessionDetailDisconnectBtn.IsEnabled = false;
        }

        List<SessionFileDetailRow> rows;
        if (session.RecentFiles.Count > 0)
        {
            rows = BuildRecentSessionFileRows(session.RecentFiles);
            int openCount = session.RecentFiles.Count(r => r.IsOpen);
            int recentCount = session.RecentFiles.Count - openCount;
            SessionDetailHandlesText.Text = recentCount > 0
                ? $"{openCount} open • {recentCount} recent"
                : $"{openCount} open";
        }
        else
        {
            rows = BuildGroupedSessionFileRows(session.OpenFiles);
            SessionDetailHandlesText.Text = rows.Count == session.OpenFileCount
                ? session.OpenFileCount.ToString()
                : $"{session.OpenFileCount} ({rows.Count} unique)";
        }

        _sessionDetailFiles.Clear();
        foreach (var row in rows)
        {
            _sessionDetailFiles.Add(row);
        }

        SessionDetailEmptyText.Visibility = _sessionDetailFiles.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private static List<SessionFileDetailRow> BuildRecentSessionFileRows(IEnumerable<SessionFileAccessDto> entries)
    {
        var readBg = (SolidColorBrush)new BrushConverter().ConvertFromString("#064E3B")!;
        var readFg = (SolidColorBrush)new BrushConverter().ConvertFromString("#6EE7B7")!;
        var writeBg = (SolidColorBrush)new BrushConverter().ConvertFromString("#78350F")!;
        var writeFg = (SolidColorBrush)new BrushConverter().ConvertFromString("#FCD34D")!;
        var openBg = (SolidColorBrush)new BrushConverter().ConvertFromString("#164E63")!;
        var openFg = (SolidColorBrush)new BrushConverter().ConvertFromString("#67E8F9")!;
        var recentBg = (SolidColorBrush)new BrushConverter().ConvertFromString("#1E293B")!;
        var recentFg = (SolidColorBrush)new BrushConverter().ConvertFromString("#94A3B8")!;
        readBg.Freeze(); readFg.Freeze();
        writeBg.Freeze(); writeFg.Freeze();
        openBg.Freeze(); openFg.Freeze();
        recentBg.Freeze(); recentFg.Freeze();

        var nowUtc = DateTimeOffset.UtcNow;
        var list = new List<SessionFileDetailRow>();
        foreach (var item in entries)
        {
            bool isWrite = item.Access.Contains("Write", StringComparison.OrdinalIgnoreCase);
            string stateLabel = item.IsOpen
                ? (item.HandleCount > 1 ? $"OPEN ×{item.HandleCount}" : "OPEN")
                : "RECENT";

            string activityText;
            if (item.IsOpen)
            {
                var openAge = nowUtc - item.FirstOpenedUtc;
                if (openAge < TimeSpan.Zero) openAge = TimeSpan.Zero;
                activityText = openAge.TotalSeconds < 2 ? "Open now" : $"Open {FormatShortElapsed(openAge)}";
            }
            else
            {
                var ago = nowUtc - item.LastAccessedUtc;
                if (ago < TimeSpan.Zero) ago = TimeSpan.Zero;
                activityText = ago.TotalSeconds < 2 ? "Just now" : $"{FormatShortElapsed(ago)} ago";
            }

            string tooltip = item.IsOpen
                ? $"{item.Path}\nState: Active ({item.HandleCount} handle{(item.HandleCount == 1 ? "" : "s")})\nAccess: {item.Access} • Last accessed: {item.LastAccessedUtc.ToLocalTime():HH:mm:ss}"
                : $"{item.Path}\nState: Closed (pinned recent access)\nAccess: {item.Access} • Last accessed: {item.LastAccessedUtc.ToLocalTime():HH:mm:ss}";

            list.Add(new SessionFileDetailRow
            {
                FilePath = item.Path,
                AccessLabel = item.Access,
                DurationLabel = activityText,
                HandleCount = item.HandleCount,
                StateLabel = stateLabel,
                StateBg = item.IsOpen ? openBg : recentBg,
                StateFg = item.IsOpen ? openFg : recentFg,
                TooltipText = tooltip,
                AccessBg = isWrite ? writeBg : readBg,
                AccessFg = isWrite ? writeFg : readFg
            });
        }

        return list;
    }

    private static string FormatShortElapsed(TimeSpan elapsed)
    {
        if (elapsed.TotalHours >= 1) return $"{(int)elapsed.TotalHours}h {elapsed.Minutes}m";
        if (elapsed.TotalMinutes >= 1) return $"{elapsed.Minutes}m {elapsed.Seconds}s";
        return $"{Math.Max(1, (int)elapsed.TotalSeconds)}s";
    }

    private static List<SessionFileDetailRow> BuildGroupedSessionFileRows(IEnumerable<string> rawEntries)
    {
        var readBg = (SolidColorBrush)new BrushConverter().ConvertFromString("#064E3B")!;
        var readFg = (SolidColorBrush)new BrushConverter().ConvertFromString("#6EE7B7")!;
        var writeBg = (SolidColorBrush)new BrushConverter().ConvertFromString("#78350F")!;
        var writeFg = (SolidColorBrush)new BrushConverter().ConvertFromString("#FCD34D")!;
        var openBg = (SolidColorBrush)new BrushConverter().ConvertFromString("#164E63")!;
        var openFg = (SolidColorBrush)new BrushConverter().ConvertFromString("#67E8F9")!;
        readBg.Freeze();
        readFg.Freeze();
        writeBg.Freeze();
        writeFg.Freeze();
        openBg.Freeze();
        openFg.Freeze();

        var parsed = new List<(string Path, string Access, string Duration)>();
        foreach (var raw in rawEntries)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            int idx = raw.LastIndexOf(" [", StringComparison.Ordinal);
            if (idx > 0 && raw.EndsWith(']'))
            {
                string path = raw[..idx];
                string meta = raw[(idx + 2)..^1];
                int comma = meta.IndexOf(',');
                if (comma > 0)
                {
                    string access = meta[..comma].Trim();
                    string dur = meta[(comma + 1)..].Trim();
                    parsed.Add((path, access, dur));
                    continue;
                }
            }
            parsed.Add((raw, "Open", "-"));
        }

        return parsed
            .GroupBy(x => (Path: x.Path.ToUpperInvariant(), Access: x.Access.ToUpperInvariant()))
            .Select(g =>
            {
                var first = g.First();
                int count = g.Count();
                bool isWrite = first.Access.Contains("Write", StringComparison.OrdinalIgnoreCase);
                string tooltip = count > 1
                    ? $"{first.Path}\nAccess: {first.Access}\n{count} active handles ({string.Join(", ", g.Select(x => x.Duration))})"
                    : $"{first.Path}\nAccess: {first.Access} • Open for {first.Duration}";

                return new SessionFileDetailRow
                {
                    FilePath = first.Path,
                    AccessLabel = first.Access,
                    DurationLabel = first.Duration,
                    HandleCount = count,
                    StateLabel = count > 1 ? $"OPEN ×{count}" : "OPEN",
                    StateBg = openBg,
                    StateFg = openFg,
                    TooltipText = tooltip,
                    AccessBg = isWrite ? writeBg : readBg,
                    AccessFg = isWrite ? writeFg : readFg
                };
            })
            .ToList();
    }

    private async void CopySessionDetailsBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_inspectedSessionSnapshot is null) return;

        var lines = new List<string>
        {
            $"Session: {SessionDetailIpText.Text} ({SessionDetailStatusText.Text})",
            $"Device / User: {SessionDetailDeviceUserText.Text}",
            $"Protocol & Age: {SessionDetailProtoText.Text}",
            $"Tracked Files: {SessionDetailHandlesText.Text}"
        };

        if (_sessionDetailFiles.Count > 0)
        {
            lines.Add("Accessed Files & Folders (Latest First):");
            foreach (var f in _sessionDetailFiles)
            {
                lines.Add($"  - {f.FilePath} [{f.StateLabel}, {f.AccessLabel}, {f.DurationLabel}]");
            }
        }

        Wpf.Clipboard.SetText(string.Join(Environment.NewLine, lines));
        CopySessionDetailsBtn.Content = "Copied!";
        await Task.Delay(1200);
        CopySessionDetailsBtn.Content = "Copy Session Info";
    }

    private async void SessionDetailDisconnectBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_inspectedSessionSnapshot is null) return;
        await DisconnectSessionsAsync(new[] { _inspectedSessionSnapshot });
    }

    private async void SessionDetailBlockBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_inspectedSessionSnapshot is null) return;
        await BlockAndDisconnectSessionsAsync(new[] { _inspectedSessionSnapshot });
    }

    private async void DisconnectClientBtn_Click(object sender, RoutedEventArgs e)
    {
        var selected = SessionsGrid.SelectedItems.OfType<ActiveSessionDto>().ToList();
        if (selected.Count == 0)
        {
            await ShowInfoAsync("Disconnect", "Select one or more connected devices first.");
            return;
        }

        await DisconnectSessionsAsync(selected);
    }

    private async void DisconnectBlockClientBtn_Click(object sender, RoutedEventArgs e)
    {
        var selected = SessionsGrid.SelectedItems.OfType<ActiveSessionDto>().ToList();
        if (selected.Count == 0)
        {
            await ShowInfoAsync("Block IP", "Select one or more connected devices first.");
            return;
        }

        await BlockAndDisconnectSessionsAsync(selected);
    }

    private async Task DisconnectSessionsAsync(IReadOnlyList<ActiveSessionDto> sessions)
    {
        string prompt = sessions.Count == 1
            ? $"Disconnect {sessions[0].ClientEndPoint} ({sessions[0].Username})?"
            : $"Disconnect {sessions.Count} selected devices?";

        if (!await ShowConfirmAsync("Confirm Disconnect", prompt, "Disconnect"))
        {
            return;
        }

        var errors = new List<string>();
        foreach (var session in sessions)
        {
            var resp = await _pipe.DisconnectClientAsync(session.ClientEndPoint);
            if (!resp.Success)
            {
                errors.Add($"{session.ClientEndPoint}: {resp.Message}");
            }
        }

        if (errors.Count > 0)
        {
            await ShowInfoAsync("Disconnect Result", string.Join(Environment.NewLine, errors));
        }

        await RefreshStatusAsync();
    }

    private async Task BlockAndDisconnectSessionsAsync(IReadOnlyList<ActiveSessionDto> sessions)
    {
        var targets = new List<(ActiveSessionDto Session, string ClientIp)>();
        bool skippedLoopback = false;

        foreach (var session in sessions)
        {
            if (!IPEndPoint.TryParse(session.ClientEndPoint.Trim(), out var ep))
            {
                continue;
            }

            if (IPAddress.IsLoopback(ep.Address))
            {
                skippedLoopback = true;
                continue;
            }

            var clientIp = ep.Address.IsIPv4MappedToIPv6 ? ep.Address.MapToIPv4().ToString() : ep.Address.ToString();
            targets.Add((session, clientIp));
        }

        if (targets.Count == 0)
        {
            await ShowInfoAsync(
                skippedLoopback ? "Loopback Protected" : "Error",
                skippedLoopback
                    ? "Loopback addresses (127.0.0.1 / ::1) cannot be blocked."
                    : "Could not parse a valid IP address from the selected session(s).");
            return;
        }

        var uniqueIps = targets.Select(t => t.ClientIp).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        string confirmMsg = uniqueIps.Count == 1
            ? $"Disconnect {targets[0].Session.ClientEndPoint} ({targets[0].Session.Username}) and block IP '{uniqueIps[0]}' from reconnecting?"
            : $"Disconnect {targets.Count} selected session(s) and block {uniqueIps.Count} IP address(es)?\n\n{string.Join(", ", uniqueIps)}";

        if (!await ShowConfirmAsync("Block IP", confirmMsg, "Block"))
        {
            return;
        }

        _config.Server.EnableIpFilter = true;
        _config.Server.AllowedIpRules ??= new List<string>();
        _config.Server.BlockedIpRules ??= new List<string>();

        foreach (var ip in uniqueIps)
        {
            _config.Server.AllowedIpRules.RemoveAll(r => string.Equals(r.Trim(), ip, StringComparison.OrdinalIgnoreCase));
            if (!_config.Server.BlockedIpRules.Any(r => string.Equals(r.Trim(), ip, StringComparison.OrdinalIgnoreCase)))
            {
                _config.Server.BlockedIpRules.Add(ip);
            }
        }

        await AutoSaveAndApplyAsync();
        foreach (var target in targets)
        {
            await _pipe.DisconnectClientAsync(target.Session.ClientEndPoint);
        }
        await RefreshStatusAsync();
    }

    // --- Shares (In-Window Overlay Modal) ---
    private void BrowseFolderBtn_Click(object sender, RoutedEventArgs e)
    {
        if (TryBrowseFolder(NewSharePathBox.Text.Trim(), out var chosen))
        {
            NewSharePathBox.Text = chosen;
            var folderName = Path.GetFileName(chosen.TrimEnd('\\'));
            if (!string.IsNullOrWhiteSpace(folderName))
            {
                NewShareNameBox.Text = folderName.Replace(" ", "_");
            }
        }
    }

    private static bool TryBrowseFolder(string currentPath, out string selectedPath)
    {
        using var dialog = new WinForms.FolderBrowserDialog
        {
            Description = "Select a local folder to share",
            UseDescriptionForTitle = true
        };
        if (Directory.Exists(currentPath))
        {
            dialog.SelectedPath = currentPath;
        }

        if (dialog.ShowDialog() == WinForms.DialogResult.OK && !string.IsNullOrWhiteSpace(dialog.SelectedPath))
        {
            selectedPath = dialog.SelectedPath;
            return true;
        }

        selectedPath = string.Empty;
        return false;
    }

    private async void AddShareBtn_Click(object sender, RoutedEventArgs e)
    {
        var name = NewShareNameBox.Text.Trim();
        var path = NewSharePathBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(path))
        {
            await ShowInfoAsync("Validation", "Enter both a Share Name and Folder Path.");
            return;
        }

        if (_shares.Any(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            await ShowInfoAsync("Duplicate Share", $"A shared folder named '{name}' already exists.");
            return;
        }

        _shares.Add(new ShareConfig
        {
            Name = name,
            LocalPath = path,
            AllowAllAuthenticatedRead = true,
            AllowAllAuthenticatedWrite = NewShareAllowWriteCheck.IsChecked == true,
            IsEnabled = true
        });

        await AutoSaveAndApplyAsync();
    }

    private void AddShareModalBtn_Click(object sender, RoutedEventArgs e) => OpenShareOverlay(-1, null);
    private void SharesGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (IsInsideInteractiveRowControl(e.OriginalSource as DependencyObject)) return;
        EditShareBtn_Click(sender, e);
    }

    private async void EditShareBtn_Click(object sender, RoutedEventArgs e)
    {
        if (SharesGrid.SelectedItem is not ShareConfig selected)
        {
            await ShowInfoAsync("Edit Share", "Select a shared folder first.");
            return;
        }

        OpenShareOverlay(_shares.IndexOf(selected), selected);
    }

    private void OpenShareOverlay(int index, ShareConfig? existingShare)
    {
        _editingShareIndex = index;
        _editingShareOriginalName = existingShare?.Name;

        ShareEditorTitleText.Text = existingShare is null ? "Add Shared Folder" : $"Edit Share — {existingShare.Name}";
        ModalShareNameBox.Text = existingShare?.Name ?? string.Empty;
        ModalSharePathBox.Text = existingShare?.LocalPath ?? string.Empty;
        ModalShareEnabledCheck.IsChecked = existingShare?.IsEnabled ?? true;

        if (existingShare is null)
            ModalModeAllReadRadio.IsChecked = true;
        else if (existingShare.AllowAllAuthenticatedWrite)
            ModalModeAllWriteRadio.IsChecked = true;
        else if (existingShare.AllowAllAuthenticatedRead)
            ModalModeAllReadRadio.IsChecked = true;
        else
            ModalModeCustomRadio.IsChecked = true;

        _sharePermissionRows.Clear();
        foreach (var user in _users)
        {
            string level = "None";
            if (existingShare is not null)
            {
                if (existingShare.ReadWriteUsers.Contains(user.Username, StringComparer.OrdinalIgnoreCase))
                    level = "ReadWrite";
                else if (existingShare.ReadOnlyUsers.Contains(user.Username, StringComparer.OrdinalIgnoreCase))
                    level = "Read";
            }

            _sharePermissionRows.Add(new ShareUserPermissionRow { Username = user.Username, IsGroup = false, AccessLevel = level });
        }

        foreach (var group in _groups)
        {
            string level = "None";
            if (existingShare is not null)
            {
                if ((existingShare.ReadWriteGroups ?? new List<string>()).Contains(group.Name, StringComparer.OrdinalIgnoreCase))
                    level = "ReadWrite";
                else if ((existingShare.ReadOnlyGroups ?? new List<string>()).Contains(group.Name, StringComparer.OrdinalIgnoreCase))
                    level = "Read";
            }

            _sharePermissionRows.Add(new ShareUserPermissionRow { Username = group.Name, IsGroup = true, AccessLevel = level });
        }

        UpdateModalShareGridState();
        ShareEditorOverlay.Visibility = Visibility.Visible;
        ModalShareNameBox.Focus();
    }

    private void ModalShareAccessMode_Changed(object sender, RoutedEventArgs e) => UpdateModalShareGridState();

    private void UpdateModalShareGridState()
    {
        if (ModalUserPermGrid is null) return;
        ModalUserPermGrid.IsEnabled = ModalModeAllWriteRadio.IsChecked != true;
        ModalUserPermGrid.Opacity = ModalModeAllWriteRadio.IsChecked == true ? 0.45 : 1.0;
    }

    private void ModalShareBrowseBtn_Click(object sender, RoutedEventArgs e)
    {
        if (TryBrowseFolder(ModalSharePathBox.Text.Trim(), out var chosen))
        {
            ModalSharePathBox.Text = chosen;
            if (string.IsNullOrWhiteSpace(ModalShareNameBox.Text))
            {
                var folderName = Path.GetFileName(chosen.TrimEnd('\\'));
                if (!string.IsNullOrWhiteSpace(folderName))
                {
                    ModalShareNameBox.Text = folderName.Replace(" ", "_");
                }
            }
        }
    }

    private void ModalShareCancelBtn_Click(object sender, RoutedEventArgs e) => ShareEditorOverlay.Visibility = Visibility.Collapsed;

    private async void ModalShareSaveBtn_Click(object sender, RoutedEventArgs e)
    {
        var name = ModalShareNameBox.Text.Trim();
        var path = ModalSharePathBox.Text.Trim();

        if (string.IsNullOrWhiteSpace(name) || name.IndexOfAny(InvalidShareChars) >= 0)
        {
            await ShowInfoAsync("Invalid Share Name", "Enter a valid Share Name (cannot be empty or contain \\ / : * ? \" < > |).");
            return;
        }

        if (string.IsNullOrWhiteSpace(path))
        {
            await ShowInfoAsync("Validation", "Enter or browse a Local Folder Path.");
            return;
        }

        bool nameTaken = _shares.Any(s =>
            string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(s.Name, _editingShareOriginalName, StringComparison.OrdinalIgnoreCase));

        if (nameTaken)
        {
            await ShowInfoAsync("Duplicate Share", $"A share named '{name}' already exists.");
            return;
        }

        if (!Directory.Exists(path))
        {
            if (!await ShowConfirmAsync("Folder Not Found", $"The folder '{path}' does not exist yet.\n\nCreate this folder automatically?", "Create"))
            {
                return;
            }

            try
            {
                Directory.CreateDirectory(path);
            }
            catch (Exception ex)
            {
                await ShowInfoAsync("Error", $"Could not create folder: {ex.Message}");
                return;
            }
        }

        bool allowAllRead = ModalModeAllReadRadio.IsChecked == true;
        bool allowAllWrite = ModalModeAllWriteRadio.IsChecked == true;
        var roUsers = _sharePermissionRows.Where(r => !r.IsGroup && r.AccessLevel == "Read").Select(r => r.Username).ToList();
        var rwUsers = _sharePermissionRows.Where(r => !r.IsGroup && r.AccessLevel == "ReadWrite").Select(r => r.Username).ToList();
        var roGroups = _sharePermissionRows.Where(r => r.IsGroup && r.AccessLevel == "Read").Select(r => r.Username).ToList();
        var rwGroups = _sharePermissionRows.Where(r => r.IsGroup && r.AccessLevel == "ReadWrite").Select(r => r.Username).ToList();

        if (!allowAllRead && !allowAllWrite &&
            roUsers.Count == 0 && rwUsers.Count == 0 && roGroups.Count == 0 && rwGroups.Count == 0)
        {
            if (!await ShowConfirmAsync("No User Access Granted", "No users or groups have access in custom mode yet. Save anyway?", "Save"))
            {
                return;
            }
        }

        var result = new ShareConfig
        {
            Name = name,
            LocalPath = path,
            AllowAllAuthenticatedRead = allowAllRead,
            AllowAllAuthenticatedWrite = allowAllWrite,
            ReadOnlyUsers = roUsers,
            ReadWriteUsers = rwUsers,
            ReadOnlyGroups = roGroups,
            ReadWriteGroups = rwGroups,
            IsEnabled = ModalShareEnabledCheck.IsChecked == true
        };

        if (_editingShareIndex >= 0 && _editingShareIndex < _shares.Count)
            _shares[_editingShareIndex] = result;
        else
            _shares.Add(result);

        ShareEditorOverlay.Visibility = Visibility.Collapsed;
        await AutoSaveAndApplyAsync();
    }

    private void CopyShareUncBtn_Click(object sender, RoutedEventArgs e)
    {
        if (SharesGrid.SelectedItem is ShareConfig selected)
        {
            Wpf.Clipboard.SetText($@"\\{_selectedHostAddress}\{selected.Name}");
        }
    }

    private void CopyNetUseBtn_Click(object sender, RoutedEventArgs e)
    {
        if (SharesGrid.SelectedItem is ShareConfig selected)
        {
            Wpf.Clipboard.SetText($@"net use Z: \\{_selectedHostAddress}\{selected.Name} /user:{GetSampleUsername()} <password> /persistent:yes");
        }
    }

    private void OpenShareFolderBtn_Click(object sender, RoutedEventArgs e)
    {
        if (SharesGrid.SelectedItem is ShareConfig selected && Directory.Exists(selected.LocalPath))
        {
            Process.Start("explorer.exe", selected.LocalPath);
        }
    }

    // --- Shared DataGrid Right-Click Selection & Guard ---
    private void DataGrid_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not System.Windows.Controls.DataGrid ownerGrid)
        {
            return;
        }

        var current = e.OriginalSource as DependencyObject;
        while (current is not null && current is not System.Windows.Controls.DataGridRow)
        {
            current = current is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(current)
                : LogicalTreeHelper.GetParent(current);
        }

        ApplyRightClickSelection(ownerGrid, current as System.Windows.Controls.DataGridRow);
    }

    public static void ApplyRightClickSelection(
        System.Windows.Controls.DataGrid ownerGrid,
        System.Windows.Controls.DataGridRow? row)
    {
        if (row is not null)
        {
            if (!row.IsSelected)
            {
                if (ownerGrid.SelectionMode == System.Windows.Controls.DataGridSelectionMode.Single)
                {
                    ownerGrid.SelectedItem = row.Item;
                }
                else
                {
                    ownerGrid.SelectedItems.Clear();
                    row.IsSelected = true;
                }
            }
            row.Focus();
        }
        else
        {
            ownerGrid.SelectedItem = null;
        }
    }

    private void DataGrid_ContextMenuOpening(object sender, System.Windows.Controls.ContextMenuEventArgs e)
    {
        if (sender is System.Windows.Controls.DataGrid grid && grid.SelectedItem is null)
        {
            e.Handled = true;
        }
    }

    private async void ShareActiveCheck_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.CheckBox cb && cb.DataContext is ShareConfig share)
        {
            share.IsEnabled = cb.IsChecked == true;
            await AutoSaveAndApplyAsync();
        }
    }

    private async void RemoveShareRowBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && btn.DataContext is ShareConfig share)
        {
            await RemoveShareAsync(share);
        }
    }

    private async void ToggleShareBtn_Click(object sender, RoutedEventArgs e)
    {
        if (SharesGrid.SelectedItem is ShareConfig selected)
        {
            selected.IsEnabled = !selected.IsEnabled;
            await AutoSaveAndApplyAsync();
        }
    }

    private async void RemoveShareBtn_Click(object sender, RoutedEventArgs e)
    {
        if (SharesGrid.SelectedItem is ShareConfig selected)
        {
            await RemoveShareAsync(selected);
        }
    }

    private async Task RemoveShareAsync(ShareConfig share)
    {
        if (!await ShowConfirmAsync("Remove Share", $"Stop sharing '{share.Name}'? (Your files on disk will NOT be deleted.)", "Remove"))
        {
            return;
        }

        _shares.Remove(share);
        await AutoSaveAndApplyAsync();
    }

    // --- Users (In-Window Overlay Modal) ---
    private void AddUserModalBtn_Click(object sender, RoutedEventArgs e) => OpenUserOverlay(-1, null);
    private void UsersGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (IsInsideInteractiveRowControl(e.OriginalSource as DependencyObject)) return;
        EditUserModalBtn_Click(sender, e);
    }

    private static bool IsInsideInteractiveRowControl(DependencyObject? current)
    {
        while (current is not null && current is not System.Windows.Controls.DataGridRow)
        {
            if (current is System.Windows.Controls.CheckBox or System.Windows.Controls.Primitives.ButtonBase)
            {
                return true;
            }

            current = current is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(current)
                : LogicalTreeHelper.GetParent(current);
        }

        return false;
    }

    private async void EditUserModalBtn_Click(object sender, RoutedEventArgs e)
    {
        if (UsersGrid.SelectedItems.Count > 1)
        {
            await ShowInfoAsync("Edit User", "Select a single user to edit.");
            return;
        }

        if (UsersGrid.SelectedItem is not UserConfig selected)
        {
            await ShowInfoAsync("Edit User", "Select a user first.");
            return;
        }

        OpenUserOverlay(_users.IndexOf(selected), selected);
    }

    private void OpenUserOverlay(int index, UserConfig? existingUser)
    {
        _editingUserIndex = index;
        _editingUserOriginal = existingUser;

        ModalPasswordBox.Clear();
        ModalConfirmPasswordBox.Clear();

        if (existingUser is null)
        {
            ModalUserTitleText.Text = "Add User";
            ModalUserSubtitleText.Text = "Create a login account for someone connecting to your shared folders.";
            ModalUsernameBox.Text = string.Empty;
            ModalUsernameBox.IsReadOnly = false;
            ModalUsernameBox.Opacity = 1.0;
            ModalFullNameBox.Text = string.Empty;
            ModalPasswordLabelText.Text = "Password *";
            ModalPasswordPanel.Visibility = Visibility.Visible;
            ModalWindowsAuthBanner.Visibility = Visibility.Collapsed;
            ModalUserEnabledCheck.IsChecked = true;
            ModalUserSaveBtn.Content = "Create User";
            UserEditorOverlay.Visibility = Visibility.Visible;
            ModalUsernameBox.Focus();
        }
        else if (existingUser.UseWindowsAuth)
        {
            ModalUserTitleText.Text = $"Edit Windows User — {existingUser.Username}";
            ModalUserSubtitleText.Text = "Update display name or turn this imported Windows account on or off.";
            ModalUsernameBox.Text = existingUser.Username;
            ModalUsernameBox.IsReadOnly = true;
            ModalUsernameBox.Opacity = 0.7;
            ModalFullNameBox.Text = existingUser.FullName;
            ModalPasswordPanel.Visibility = Visibility.Collapsed;
            ModalWindowsAuthBanner.Visibility = Visibility.Visible;
            ModalUserEnabledCheck.IsChecked = existingUser.IsEnabled;
            ModalUserSaveBtn.Content = "Save Changes";
            UserEditorOverlay.Visibility = Visibility.Visible;
            ModalFullNameBox.Focus();
        }
        else
        {
            ModalUserTitleText.Text = $"Edit User — {existingUser.Username}";
            ModalUserSubtitleText.Text = "Update name, turn the account on or off, or set a new password.";
            ModalUsernameBox.Text = existingUser.Username;
            ModalUsernameBox.IsReadOnly = true;
            ModalUsernameBox.Opacity = 0.7;
            ModalFullNameBox.Text = existingUser.FullName;
            ModalPasswordLabelText.Text = "New Password (leave blank to keep current password)";
            ModalPasswordPanel.Visibility = Visibility.Visible;
            ModalWindowsAuthBanner.Visibility = Visibility.Collapsed;
            ModalUserEnabledCheck.IsChecked = existingUser.IsEnabled;
            ModalUserSaveBtn.Content = "Save Changes";
            UserEditorOverlay.Visibility = Visibility.Visible;
            ModalFullNameBox.Focus();
        }
    }

    private void ModalUserCancelBtn_Click(object sender, RoutedEventArgs e) => UserEditorOverlay.Visibility = Visibility.Collapsed;

    private async void ModalUserSaveBtn_Click(object sender, RoutedEventArgs e)
    {
        var username = ModalUsernameBox.Text.Trim();
        var fullName = ModalFullNameBox.Text.Trim();
        bool isWindowsAuth = _editingUserOriginal?.UseWindowsAuth == true;
        var password = isWindowsAuth ? string.Empty : ModalPasswordBox.Password;
        var confirm = isWindowsAuth ? string.Empty : ModalConfirmPasswordBox.Password;

        if (string.IsNullOrWhiteSpace(username) || username.Contains(' ') || username.Contains('\\') || username.Contains('/'))
        {
            await ShowInfoAsync("Invalid Username", "Enter a valid Username (cannot be empty or contain spaces, \\, or /).");
            return;
        }

        if (_editingUserOriginal is null)
        {
            if (_users.Any(u => string.Equals(u.Username, username, StringComparison.OrdinalIgnoreCase)))
            {
                await ShowInfoAsync("Duplicate User", $"User '{username}' already exists.");
                return;
            }

            if (string.IsNullOrEmpty(password))
            {
                await ShowInfoAsync("Password Required", "Password is required for a new user.");
                return;
            }
        }

        if (!isWindowsAuth && (!string.IsNullOrEmpty(password) || !string.IsNullOrEmpty(confirm)) && password != confirm)
        {
            await ShowInfoAsync("Validation", "Passwords do not match.");
            return;
        }

        var result = new UserConfig
        {
            Username = username,
            FullName = fullName,
            Password = password,
            HasPassword = !isWindowsAuth && (!string.IsNullOrEmpty(password) || (_editingUserOriginal?.HasPassword ?? false)),
            UseWindowsAuth = isWindowsAuth,
            IsEnabled = ModalUserEnabledCheck.IsChecked == true
        };

        if (_editingUserIndex >= 0 && _editingUserIndex < _users.Count)
            _users[_editingUserIndex] = result;
        else
            _users.Add(result);

        ModalPasswordBox.Clear();
        ModalConfirmPasswordBox.Clear();
        UserEditorOverlay.Visibility = Visibility.Collapsed;
        await AutoSaveAndApplyAsync();
    }

    // --- Selective Windows User Import ---
    private async void ImportWindowsUsersBtn_Click(object sender, RoutedEventArgs e) =>
        await OpenImportWindowsModalAsync(fromSetup: false);

    private async void SetupImportWindowsBtn_Click(object sender, RoutedEventArgs e) =>
        await OpenImportWindowsModalAsync(fromSetup: true);

    private async Task OpenImportWindowsModalAsync(bool fromSetup)
    {
        _importFromSetup = fromSetup;
        var (ok, accounts, msg) = await _pipe.GetWindowsUsersAsync();
        if (!ok)
        {
            await ShowInfoAsync("Import Windows Users", $"Could not read Windows user accounts:\n{msg}");
            return;
        }

        if (accounts.Count == 0)
        {
            await ShowInfoAsync("Import Windows Users", "No enabled Windows user accounts were found on this PC.");
            return;
        }

        var existingSet = _users.Select(u => u.Username).ToHashSet(StringComparer.OrdinalIgnoreCase);
        _importWindowsRows.Clear();
        foreach (var acct in accounts)
        {
            bool already = existingSet.Contains(acct.Username);
            _importWindowsRows.Add(new ImportWindowsUserRow
            {
                Username = acct.Username,
                FullName = acct.FullName,
                HasEmptyPassword = acct.HasEmptyPassword,
                IsAlreadyImported = already,
                IsSelected = already
            });
        }

        ImportWinSearchBox.Text = string.Empty;
        UpdateImportWinConfirmLabel();
        ImportWindowsUsersOverlay.Visibility = Visibility.Visible;
        ImportWinSearchBox.Focus();
    }

    private void ImportWinSearchBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e) =>
        CollectionViewSource.GetDefaultView(_importWindowsRows)?.Refresh();

    private void ImportWinSelectAllBtn_Click(object sender, RoutedEventArgs e)
    {
        foreach (var row in _importWindowsRows.Where(r => r.CanSelect && FilterImportWinItem(r)))
        {
            row.IsSelected = true;
        }
        UpdateImportWinConfirmLabel();
    }

    private void ImportWinClearAllBtn_Click(object sender, RoutedEventArgs e)
    {
        foreach (var row in _importWindowsRows.Where(r => r.CanSelect))
        {
            row.IsSelected = false;
        }
        UpdateImportWinConfirmLabel();
    }

    private void ImportWinRowCheck_Click(object sender, RoutedEventArgs e) => UpdateImportWinConfirmLabel();

    private void UpdateImportWinConfirmLabel()
    {
        int count = _importWindowsRows.Count(r => r.CanSelect && r.IsSelected);
        ImportWinConfirmBtn.Content = count > 0 ? $"Import Selected ({count})" : "Import Selected";
        ImportWinConfirmBtn.IsEnabled = count > 0;
    }

    private void ImportWinCancelBtn_Click(object sender, RoutedEventArgs e) =>
        ImportWindowsUsersOverlay.Visibility = Visibility.Collapsed;

    private async void ImportWinConfirmBtn_Click(object sender, RoutedEventArgs e)
    {
        var toImport = _importWindowsRows.Where(r => r.CanSelect && r.IsSelected).ToList();
        if (toImport.Count == 0)
        {
            await ShowInfoAsync("Import Windows Users", "Select at least one Windows user account to import.");
            return;
        }

        foreach (var item in toImport)
        {
            if (_users.Any(u => string.Equals(u.Username, item.Username, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            _users.Add(new UserConfig
            {
                Username = item.Username,
                FullName = item.FullName,
                Password = string.Empty,
                HasPassword = false,
                UseWindowsAuth = true,
                IsEnabled = true
            });
        }

        ImportWindowsUsersOverlay.Visibility = Visibility.Collapsed;
        bool saved = await AutoSaveAndApplyAsync();
        if (saved && _importFromSetup && !_isServerRunning)
        {
            var startResp = await _pipe.SendCommandAsync(PipeCommands.StartServer);
            if (!startResp.Success)
            {
                await ShowInfoAsync("Server Start", startResp.Message);
            }
            await RefreshStatusAsync();
        }
    }

    private async void UserActiveCheck_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.CheckBox cb && cb.DataContext is UserConfig user)
        {
            user.IsEnabled = cb.IsChecked == true;
            await AutoSaveAndApplyAsync();
        }
    }

    private async void RemoveUserRowBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && btn.DataContext is UserConfig user)
        {
            await RemoveUserAsync(user);
        }
    }

    private void UsersGrid_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e) =>
        UpdateUserSelectionUi();

    private void UpdateUserSelectionUi()
    {
        int selectedCount = UsersGrid.SelectedItems.Count;
        RemoveSelectedUsersBtn.IsEnabled = selectedCount > 0;
        RemoveSelectedUsersBtn.Content = selectedCount > 1
            ? $"Remove Selected ({selectedCount})"
            : "Remove Selected";

        // x:Name inside a ContextMenu lives in a separate namescope and stays null,
        // so resolve the (only) Danger item of the Users grid menu by its Tag.
        var removeMenuItem = UsersGrid.ContextMenu?.Items
            .OfType<System.Windows.Controls.MenuItem>()
            .FirstOrDefault(m => string.Equals(m.Tag as string, "Danger", StringComparison.Ordinal));
        if (removeMenuItem is not null)
        {
            removeMenuItem.Header = selectedCount > 1
                ? $"Remove {selectedCount} Users"
                : "Remove User";
        }
    }

    private async void ToggleUserBtn_Click(object sender, RoutedEventArgs e)
    {
        if (UsersGrid.SelectedItems.Count > 1)
        {
            await ShowInfoAsync("Enable / Disable", "Select a single user to enable or disable.");
            return;
        }

        if (UsersGrid.SelectedItem is UserConfig selected)
        {
            selected.IsEnabled = !selected.IsEnabled;
            await AutoSaveAndApplyAsync();
        }
    }

    private async void RemoveUserBtn_Click(object sender, RoutedEventArgs e)
    {
        var selected = UsersGrid.SelectedItems.OfType<UserConfig>().ToList();
        if (selected.Count > 0)
        {
            await RemoveUsersAsync(selected);
        }
    }

    private async void RemoveSelectedUsersBtn_Click(object sender, RoutedEventArgs e)
    {
        var selected = UsersGrid.SelectedItems.OfType<UserConfig>().ToList();
        if (selected.Count > 0)
        {
            await RemoveUsersAsync(selected);
        }
    }

    private Task RemoveUserAsync(UserConfig user) => RemoveUsersAsync(new[] { user });

    private async Task RemoveUsersAsync(IReadOnlyList<UserConfig> usersToRemove)
    {
        if (usersToRemove.Count == 0)
        {
            return;
        }

        bool removingAllUsers = usersToRemove.Count >= _users.Count;
        if (removingAllUsers)
        {
            string title = usersToRemove.Count == 1 ? "Remove Last User" : "Remove All Users";
            string message = usersToRemove.Count == 1
                ? "Removing the last user will stop file sharing and return to the Welcome setup screen.\n\nContinue?"
                : $"Removing all {usersToRemove.Count} user accounts will stop file sharing and return to the Welcome setup screen.\n\nContinue?";
            if (!await ShowConfirmAsync(title, message, "Remove"))
            {
                return;
            }
        }
        else if (usersToRemove.Count == 1)
        {
            if (!await ShowConfirmAsync("Remove User", $"Remove user '{usersToRemove[0].Username}'?", "Remove"))
            {
                return;
            }
        }
        else
        {
            var listedNames = string.Join("\n", usersToRemove.Take(10).Select(u => $"• {u.Username}"));
            if (usersToRemove.Count > 10)
            {
                listedNames += $"\n• …and {usersToRemove.Count - 10} more";
            }

            if (!await ShowConfirmAsync(
                    "Remove Users",
                    $"Remove {usersToRemove.Count} user accounts?\n\n{listedNames}\n\nTheir folder permissions will also be removed.",
                    "Remove"))
            {
                return;
            }
        }

        // Clean stale user references from all shares before saving
        var removedUsernames = usersToRemove
            .Select(u => u.Username)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var share in _shares)
        {
            share.ReadOnlyUsers.RemoveAll(u => removedUsernames.Contains(u));
            share.ReadWriteUsers.RemoveAll(u => removedUsernames.Contains(u));
        }

        // Deleted accounts also leave every group they belonged to
        foreach (var group in _groups)
        {
            group.Members.RemoveAll(m => removedUsernames.Contains(m));
        }

        foreach (var user in usersToRemove)
        {
            _users.Remove(user);
        }

        // Single save for the whole batch: if it fails, AutoSaveAndApplyAsync
        // shows the error and reloads the config, restoring the list as-is.
        await AutoSaveAndApplyAsync();
        UpdateUserSelectionUi();
    }

    // --- Groups (team-based access, like Windows local groups) ---
    private void AddGroupModalBtn_Click(object sender, RoutedEventArgs e) => OpenGroupOverlay(-1, null);

    private void GroupsGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (IsInsideInteractiveRowControl(e.OriginalSource as DependencyObject)) return;
        EditGroupModalBtn_Click(sender, e);
    }

    private async void EditGroupModalBtn_Click(object sender, RoutedEventArgs e)
    {
        if (GroupsGrid.SelectedItem is not GroupConfig selected)
        {
            await ShowInfoAsync("Edit Group", "Select a group first.");
            return;
        }

        OpenGroupOverlay(_groups.IndexOf(selected), selected);
    }

    private void OpenGroupOverlay(int index, GroupConfig? existingGroup)
    {
        _editingGroupIndex = index;
        _editingGroupOriginalName = existingGroup?.Name;

        ModalGroupTitleText.Text = existingGroup is null ? "Add Group" : $"Edit Group — {existingGroup.Name}";
        ModalGroupNameBox.Text = existingGroup?.Name ?? string.Empty;
        ModalGroupDescriptionBox.Text = existingGroup?.Description ?? string.Empty;
        ModalGroupSaveBtn.Content = existingGroup is null ? "Create Group" : "Save Changes";

        _groupMemberRows.Clear();
        foreach (var user in _users)
        {
            _groupMemberRows.Add(new GroupMemberRow
            {
                Username = user.Username,
                AuthTypeDisplay = user.AuthTypeDisplay,
                IsSelected = existingGroup is not null &&
                             existingGroup.Members.Contains(user.Username, StringComparer.OrdinalIgnoreCase)
            });
        }

        GroupEditorOverlay.Visibility = Visibility.Visible;
        ModalGroupNameBox.Focus();
    }

    private void ModalGroupCancelBtn_Click(object sender, RoutedEventArgs e) =>
        GroupEditorOverlay.Visibility = Visibility.Collapsed;

    private async void ModalGroupSaveBtn_Click(object sender, RoutedEventArgs e)
    {
        var name = ModalGroupNameBox.Text.Trim();
        var description = ModalGroupDescriptionBox.Text.Trim();

        if (string.IsNullOrWhiteSpace(name) || name.IndexOfAny(InvalidShareChars) >= 0)
        {
            await ShowInfoAsync("Invalid Group Name", "Enter a valid Group Name (cannot be empty or contain \\ / : * ? \" < > |).");
            return;
        }

        bool nameTaken = _groups.Any(g =>
            string.Equals(g.Name, name, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(g.Name, _editingGroupOriginalName, StringComparison.OrdinalIgnoreCase));
        if (nameTaken)
        {
            await ShowInfoAsync("Duplicate Group", $"A group named '{name}' already exists.");
            return;
        }

        var result = new GroupConfig
        {
            Name = name,
            Description = description,
            Members = _groupMemberRows.Where(r => r.IsSelected).Select(r => r.Username).ToList()
        };

        // Renaming a group keeps its folder permissions by rewriting share references
        if (_editingGroupOriginalName is not null &&
            !string.Equals(_editingGroupOriginalName, name, StringComparison.OrdinalIgnoreCase))
        {
            foreach (var share in _shares)
            {
                RenameGroupReference(share.ReadOnlyGroups, _editingGroupOriginalName, name);
                RenameGroupReference(share.ReadWriteGroups, _editingGroupOriginalName, name);
            }
        }

        if (_editingGroupIndex >= 0 && _editingGroupIndex < _groups.Count)
            _groups[_editingGroupIndex] = result;
        else
            _groups.Add(result);

        GroupEditorOverlay.Visibility = Visibility.Collapsed;
        await AutoSaveAndApplyAsync();
    }

    private static void RenameGroupReference(List<string> groupNames, string oldName, string newName)
    {
        for (int i = 0; i < groupNames.Count; i++)
        {
            if (string.Equals(groupNames[i], oldName, StringComparison.OrdinalIgnoreCase))
            {
                groupNames[i] = newName;
            }
        }
    }

    private async void RemoveGroupRowBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && btn.DataContext is GroupConfig group)
        {
            await RemoveGroupAsync(group);
        }
    }

    private async void RemoveGroupBtn_Click(object sender, RoutedEventArgs e)
    {
        if (GroupsGrid.SelectedItem is GroupConfig selected)
        {
            await RemoveGroupAsync(selected);
        }
        else
        {
            await ShowInfoAsync("Remove Group", "Select a group first.");
        }
    }

    private async Task RemoveGroupAsync(GroupConfig group)
    {
        if (!await ShowConfirmAsync(
                "Remove Group",
                $"Remove group '{group.Name}'?\n\nIts {group.MemberCount} member account(s) will be kept; only the group and its folder permissions are removed.",
                "Remove"))
        {
            return;
        }

        // Clean stale group references from all shares before saving
        foreach (var share in _shares)
        {
            share.ReadOnlyGroups.RemoveAll(g => string.Equals(g, group.Name, StringComparison.OrdinalIgnoreCase));
            share.ReadWriteGroups.RemoveAll(g => string.Equals(g, group.Name, StringComparison.OrdinalIgnoreCase));
        }

        _groups.Remove(group);
        await AutoSaveAndApplyAsync();
    }

    // --- Server Settings, Port 445 & Encrypted Backup ---
    private async void ApplySettingsBtn_Click(object sender, RoutedEventArgs e)
    {
        bool smb1 = SettingSmb1Check.IsChecked == true;
        bool smb2 = SettingSmb2Check.IsChecked == true;
        bool smb3 = SettingSmb3Check.IsChecked == true;
        if (!smb1 && !smb2 && !smb3)
        {
            await ShowInfoAsync("Validation", "Keep at least one compatibility option enabled (SMB 2 or SMB 3 recommended).");
            return;
        }

        var bindIp = BindAddressCombo.SelectedValue?.ToString() ?? "0.0.0.0";
        int idleMinutes = ParseComboInt(SettingIdleTimeoutCombo, 0);
        double maxReadMb = ParseComboInt(SettingMaxReadCombo, 0);
        double maxWriteMb = ParseComboInt(SettingMaxWriteCombo, 0);
        int minFreeDiskGb = ParseComboInt(SettingMinFreeDiskCombo, 0);
        bool enableAutoBan = EnableAutoBanCheck.IsChecked == true;
        int autoBanMaxAttempts = ParseComboInt(AutoBanMaxAttemptsCombo, 5);
        int autoBanDurationMinutes = ParseComboInt(AutoBanDurationCombo, 15);
        bool enableIpFilter = EnableIpFilterCheck.IsChecked == true;

        var parsedAllowed = ParseIpRules(AllowedIpRulesBox.Text);
        var invalidAllowed = parsedAllowed.FirstOrDefault(r => !IpFilterEvaluator.IsValidRule(r));
        if (invalidAllowed is not null)
        {
            await ShowInfoAsync("Invalid Allowed IP / Subnet", $"'{invalidAllowed}' in Allowed IPs is not a valid IP address or CIDR subnet (example: 192.168.1.0/24).");
            return;
        }

        var parsedBlocked = ParseIpRules(BlockedIpRulesBox.Text);
        var invalidBlocked = parsedBlocked.FirstOrDefault(r => !IpFilterEvaluator.IsValidRule(r));
        if (invalidBlocked is not null)
        {
            await ShowInfoAsync("Invalid Blocked IP / Subnet", $"'{invalidBlocked}' in Blocked IPs is not a valid IP address or CIDR subnet (example: 192.168.1.50).");
            return;
        }

        bool networkChanged =
            !string.Equals(_config.Server.BindAddress, bindIp, StringComparison.OrdinalIgnoreCase) ||
            _config.Server.EnableSmb1 != smb1 ||
            _config.Server.EnableSmb2 != smb2 ||
            _config.Server.EnableSmb3 != smb3 ||
            _config.Server.IdleTimeoutMinutes != idleMinutes;

        if (_isServerRunning && networkChanged && _sessions.Count > 0)
        {
            if (!await ShowConfirmAsync("Restart Sharing", $"Applying network, compatibility, or idle timeout changes will briefly restart sharing and disconnect {_sessions.Count} connected device(s).\n\nContinue?", "Continue"))
            {
                return;
            }
        }

        _config.Server.BindAddress = bindIp;
        _config.Server.Port = ConfigStore.FixedSmbPort;
        _config.Server.EnableSmb1 = smb1;
        _config.Server.EnableSmb2 = smb2;
        _config.Server.EnableSmb3 = smb3;
        _config.Server.AutoFreePort445 = SettingAutoFreePortCheck.IsChecked == true;
        _config.Server.IdleTimeoutMinutes = idleMinutes;
        _config.Server.MaxReadMbPerSec = maxReadMb;
        _config.Server.MaxWriteMbPerSec = maxWriteMb;
        _config.Server.MinFreeDiskGb = minFreeDiskGb;
        _config.Server.EnableAutoBan = enableAutoBan;
        _config.Server.AutoBanMaxAttempts = autoBanMaxAttempts;
        _config.Server.AutoBanDurationMinutes = autoBanDurationMinutes;
        _config.Server.EnableIpFilter = enableIpFilter;
        _config.Server.AllowedIpRules = parsedAllowed;
        _config.Server.BlockedIpRules = parsedBlocked;
        _config.Server.IpFilterMode = enableIpFilter ? IpFilterModes.Hybrid : IpFilterModes.Disabled;
        _config.Server.IpRules = new List<string>();

        SetWindowsStartupEnabled(SettingStartWithWindowsCheck.IsChecked == true);

        if (await AutoSaveAndApplyAsync())
        {
            await ShowInfoAsync("Server Settings", "Server settings saved.");
        }
    }

    private async void UnbanIpBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && btn.Tag is string ip && !string.IsNullOrWhiteSpace(ip))
        {
            var resp = await _pipe.UnbanIpAsync(ip);
            if (!resp.Success)
            {
                await ShowInfoAsync("Unban Failed", resp.Message);
            }
            await RefreshStatusAsync();
        }
    }

    private async void UnbanAllIpsBtn_Click(object sender, RoutedEventArgs e)
    {
        var resp = await _pipe.UnbanAllIpsAsync();
        if (!resp.Success)
        {
            await ShowInfoAsync("Unban Failed", resp.Message);
        }
        await RefreshStatusAsync();
    }

    private static List<string> ParseIpRules(string raw) =>
        raw.Split(new[] { ',', ';', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
           .Distinct(StringComparer.OrdinalIgnoreCase)
           .ToList();

    private void FieldTipBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button btn || btn.Tag is not string tipText || string.IsNullOrWhiteSpace(tipText))
            return;

        FieldTipPopupText.Text = tipText;
        FieldTipPopup.PlacementTarget = btn;
        FieldTipPopup.IsOpen = false;
        FieldTipPopup.IsOpen = true;
    }

    private void RecordThroughputSample(double readBps, double writeBps)
    {
        _throughputHistory.Add((Math.Max(0, readBps), Math.Max(0, writeBps)));
        while (_throughputHistory.Count > MaxChartSamples)
        {
            _throughputHistory.RemoveAt(0);
        }
    }

    private void ThroughputChartCanvas_SizeChanged(object sender, SizeChangedEventArgs e) => RenderThroughputChart();

    private void RenderThroughputChart()
    {
        if (ThroughputChartCanvas is null || _throughputHistory.Count < 2)
            return;

        double width = ThroughputChartCanvas.ActualWidth;
        double height = ThroughputChartCanvas.ActualHeight;
        if (width < 12 || height < 12)
            return;

        double maxRaw = 0;
        for (int i = 0; i < _throughputHistory.Count; i++)
        {
            var sample = _throughputHistory[i];
            if (sample.ReadBps > maxRaw) maxRaw = sample.ReadBps;
            if (sample.WriteBps > maxRaw) maxRaw = sample.WriteBps;
        }

        double maxScale = NiceThroughputCeiling(maxRaw);
        ChartYMaxText.Text = FormatRate(maxScale);
        ChartYMidText.Text = FormatRate(maxScale / 2.0);
        ChartPeakText.Text = $"Peak: {FormatRate(maxRaw)}";

        var readPoints = new PointCollection(_throughputHistory.Count);
        var writePoints = new PointCollection(_throughputHistory.Count);
        var readArea = new PointCollection(_throughputHistory.Count + 2);
        var writeArea = new PointCollection(_throughputHistory.Count + 2);

        double bottom = height - 2;
        double plotHeight = Math.Max(1, height - 8);
        double stepX = width / Math.Max(1, _throughputHistory.Count - 1);

        readArea.Add(new Wpf.Point(0, bottom));
        writeArea.Add(new Wpf.Point(0, bottom));

        for (int i = 0; i < _throughputHistory.Count; i++)
        {
            double x = i * stepX;
            double readRatio = Math.Min(1.0, Math.Max(0.0, _throughputHistory[i].ReadBps / maxScale));
            double writeRatio = Math.Min(1.0, Math.Max(0.0, _throughputHistory[i].WriteBps / maxScale));

            double yRead = bottom - (readRatio * plotHeight);
            double yWrite = bottom - (writeRatio * plotHeight);

            var rPt = new Wpf.Point(x, yRead);
            var wPt = new Wpf.Point(x, yWrite);
            readPoints.Add(rPt);
            writePoints.Add(wPt);
            readArea.Add(rPt);
            writeArea.Add(wPt);
        }

        readArea.Add(new Wpf.Point(width, bottom));
        writeArea.Add(new Wpf.Point(width, bottom));

        ReadPolyline.Points = readPoints;
        WritePolyline.Points = writePoints;
        ReadAreaPolygon.Points = readArea;
        WriteAreaPolygon.Points = writeArea;
    }

    private static double NiceThroughputCeiling(double rawBytesPerSec)
    {
        if (rawBytesPerSec <= 1024 * 64) return 64 * 1024; // 64 KB/s minimum floor
        double padded = rawBytesPerSec * 1.15;
        double unit = 1024;
        while (padded / unit >= 1000 && unit < 1024d * 1024 * 1024)
        {
            unit *= 1024;
        }

        double normalized = padded / unit;
        double niceFactor = normalized switch
        {
            <= 1 => 1,
            <= 2 => 2,
            <= 5 => 5,
            <= 10 => 10,
            <= 25 => 25,
            <= 50 => 50,
            <= 100 => 100,
            <= 250 => 250,
            <= 500 => 500,
            _ => 1000
        };
        return niceFactor * unit;
    }

    private static int ParseComboInt(System.Windows.Controls.ComboBox combo, int fallback)
    {
        var raw = (combo.SelectedValue as string)
            ?? (combo.SelectedItem as System.Windows.Controls.ComboBoxItem)?.Tag?.ToString();
        return int.TryParse(raw, out var val) ? val : fallback;
    }

    private async void FreePortBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!await ShowConfirmAsync("Use OpenSMB on Port 445", "This switches off Windows built-in file sharing so OpenSMB can use standard Port 445.\n\nYou can still access shared folders on other PCs normally. Continue?", "Continue"))
        {
            return;
        }

        var resp = await _pipe.SendCommandAsync(PipeCommands.FreePort445, timeoutMs: 20000);
        await ShowInfoAsync("Port 445", resp.Message);
        await RefreshStatusAsync();
    }

    private async void RestoreWinBtn_Click(object sender, RoutedEventArgs e)
    {
        var resp = await _pipe.SendCommandAsync(PipeCommands.RestoreWindowsSharing, timeoutMs: 20000);
        await ShowInfoAsync("Restore Built-in Windows Sharing", resp.Message);
        await RefreshStatusAsync();
    }

    private async void ExportBackupBtn_Click(object sender, RoutedEventArgs e)
    {
        var pass = await PromptBackupPassphraseAsync(
            "Export Encrypted Backup",
            "Choose a passphrase to encrypt your shares, user accounts, and settings. You will need this passphrase to restore on another PC.",
            requireConfirm: true,
            okLabel: "Choose Save Location...");

        if (string.IsNullOrEmpty(pass)) return;

        using var dialog = new WinForms.SaveFileDialog
        {
            Filter = "OpenSMB Encrypted Backup (*.opensmb)|*.opensmb",
            FileName = $"OpenSMB-Backup-{DateTime.Now:yyyyMMdd}.opensmb",
            Title = "Save Encrypted Backup"
        };

        if (dialog.ShowDialog() != WinForms.DialogResult.OK || string.IsNullOrWhiteSpace(dialog.FileName))
        {
            return;
        }

        var (ok, backupJson, msg) = await _pipe.ExportBackupAsync(pass);
        if (!ok || string.IsNullOrWhiteSpace(backupJson))
        {
            await ShowInfoAsync("Backup Failed", msg);
            return;
        }

        try
        {
            await File.WriteAllTextAsync(dialog.FileName, backupJson);
            await ShowInfoAsync("Backup Saved", $"Encrypted backup saved cleanly:\n{dialog.FileName}");
        }
        catch (Exception ex)
        {
            await ShowInfoAsync("Save Error", $"Could not write backup file: {ex.Message}");
        }
    }

    private async void ImportBackupBtn_Click(object sender, RoutedEventArgs e)
    {
        using var dialog = new WinForms.OpenFileDialog
        {
            Filter = "OpenSMB Encrypted Backup (*.opensmb)|*.opensmb|All Files (*.*)|*.*",
            Title = "Select Encrypted Backup to Restore"
        };

        if (dialog.ShowDialog() != WinForms.DialogResult.OK || string.IsNullOrWhiteSpace(dialog.FileName))
        {
            return;
        }

        string backupContent;
        try
        {
            backupContent = await File.ReadAllTextAsync(dialog.FileName);
        }
        catch (Exception ex)
        {
            await ShowInfoAsync("Read Error", $"Could not read backup file: {ex.Message}");
            return;
        }

        var pass = await PromptBackupPassphraseAsync(
            "Restore From Backup",
            $"Enter the passphrase used when creating '{Path.GetFileName(dialog.FileName)}'. This will replace your current configuration.",
            requireConfirm: false,
            okLabel: "Restore Backup");

        if (string.IsNullOrEmpty(pass)) return;

        var resp = await _pipe.ImportBackupAsync(backupContent, pass);
        if (!resp.Success)
        {
            await ShowInfoAsync("Restore Failed", resp.Message);
            return;
        }

        await LoadConfigAsync();
        await RefreshStatusAsync();
        await ShowInfoAsync("Restore Complete", resp.Message);
    }

    // --- Search, Clean 5-Type Filtering & Startup Helpers ---
    private bool FilterOpenFileItem(object obj)
    {
        if (obj is not OpenFileRow row) return false;
        var q = OpenFilesSearchBox?.Text.Trim();
        if (string.IsNullOrEmpty(q)) return true;
        return row.Username.Contains(q, StringComparison.OrdinalIgnoreCase) ||
               row.MachineName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
               row.ClientEndPoint.Contains(q, StringComparison.OrdinalIgnoreCase) ||
               row.DisplayPath.Contains(q, StringComparison.OrdinalIgnoreCase);
    }

    private bool FilterShareItem(object obj)
    {
        if (obj is not ShareConfig share) return false;
        var q = SharesSearchBox?.Text.Trim();
        if (string.IsNullOrEmpty(q)) return true;
        return share.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
               share.LocalPath.Contains(q, StringComparison.OrdinalIgnoreCase);
    }

    private bool FilterUserItem(object obj)
    {
        if (obj is not UserConfig user) return false;
        var q = UsersSearchBox?.Text.Trim();
        if (string.IsNullOrEmpty(q)) return true;
        return user.Username.Contains(q, StringComparison.OrdinalIgnoreCase) ||
               user.FullName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
               user.AuthTypeDisplay.Contains(q, StringComparison.OrdinalIgnoreCase);
    }

    private bool FilterGroupItem(object obj)
    {
        if (obj is not GroupConfig group) return false;
        var q = GroupsSearchBox?.Text.Trim();
        if (string.IsNullOrEmpty(q)) return true;
        return group.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
               group.Description.Contains(q, StringComparison.OrdinalIgnoreCase) ||
               group.MembersDisplay.Contains(q, StringComparison.OrdinalIgnoreCase);
    }

    private bool FilterImportWinItem(object obj)
    {
        if (obj is not ImportWindowsUserRow row) return false;
        var q = ImportWinSearchBox?.Text.Trim();
        if (string.IsNullOrEmpty(q)) return true;
        return row.Username.Contains(q, StringComparison.OrdinalIgnoreCase) ||
               row.FullName.Contains(q, StringComparison.OrdinalIgnoreCase);
    }

    private void OpenFilesSearchBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e) =>
        CollectionViewSource.GetDefaultView(_openFiles)?.Refresh();

    private void SharesSearchBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e) =>
        CollectionViewSource.GetDefaultView(_shares)?.Refresh();

    private void UsersSearchBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e) =>
        CollectionViewSource.GetDefaultView(_users)?.Refresh();

    private void GroupsSearchBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e) =>
        CollectionViewSource.GetDefaultView(_groups)?.Refresh();

    private void LogsFilter_Changed(object sender, EventArgs e) => ApplyLogsFilter();

    private void LogsTimeCombo_SelectionChanged(object sender, EventArgs e)
    {
        if (CustomLogTimeBar is null) return;
        var timeTag = (LogsTimeCombo?.SelectedItem as System.Windows.Controls.ComboBoxItem)?.Tag?.ToString() ?? "All";
        CustomLogTimeBar.Visibility = string.Equals(timeTag, "Custom", StringComparison.Ordinal)
            ? Visibility.Visible
            : Visibility.Collapsed;
        ApplyLogsFilter();
    }

    private async void ApplyCustomLogTimeBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!TryGetCustomLogRange(out _, out _, out var error))
        {
            await ShowInfoAsync("Invalid Time Range", error);
            return;
        }
        ApplyLogsFilter();
    }

    private bool TryGetCustomLogRange(out DateTime fromLocal, out DateTime toLocal, out string error)
    {
        var fromDate = LogsFromDate?.SelectedDate ?? DateTime.Today;
        var toDate = LogsToDate?.SelectedDate ?? DateTime.Today;

        if (!TryParseTimeInput(LogsFromTimeBox?.Text, out var fromTime))
        {
            fromLocal = default;
            toLocal = default;
            error = "Start time must be in 24-hour HH:mm format (for example 09:30).";
            return false;
        }

        if (!TryParseTimeInput(LogsToTimeBox?.Text, out var toTime))
        {
            fromLocal = default;
            toLocal = default;
            error = "End time must be in 24-hour HH:mm format (for example 23:59).";
            return false;
        }

        fromLocal = fromDate.Date + fromTime;
        toLocal = toDate.Date + toTime;
        if (LogsToTimeBox?.Text.Trim().Count(c => c == ':') == 1)
        {
            toLocal = toLocal.AddSeconds(59);
        }

        if (toLocal < fromLocal)
        {
            error = "End date/time must be after start date/time.";
            return false;
        }

        error = string.Empty;
        return true;
    }

    private static bool TryParseTimeInput(string? raw, out TimeSpan result)
    {
        result = TimeSpan.Zero;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        return TimeSpan.TryParseExact(
            raw.Trim(),
            new[] { @"h\:mm", @"hh\:mm", @"h\:mm\:ss", @"hh\:mm\:ss" },
            CultureInfo.InvariantCulture,
            out result);
    }

    private static bool TryExtractLogTimestamp(string line, out DateTime timestamp)
    {
        timestamp = default;
        if (line.Length < 21 || line[0] != '[' || line[20] != ']')
            return false;
        return DateTime.TryParseExact(
            line.AsSpan(1, 19),
            "yyyy-MM-dd HH:mm:ss",
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out timestamp);
    }

    private void ApplyLogsFilter()
    {
        if (LogsTextBox is null) return;

        var search = LogsSearchBox?.Text.Trim() ?? string.Empty;
        var filterTag = (LogsFilterCombo?.SelectedItem as System.Windows.Controls.ComboBoxItem)?.Tag?.ToString() ?? "All";
        var timeTag = (LogsTimeCombo?.SelectedItem as System.Windows.Controls.ComboBoxItem)?.Tag?.ToString() ?? "All";

        IEnumerable<string> filtered = _rawLogLines;

        if (!string.Equals(timeTag, "All", StringComparison.Ordinal))
        {
            DateTime now = DateTime.Now;
            DateTime? rangeStart = timeTag switch
            {
                "15m" => now.AddMinutes(-15),
                "1h" => now.AddHours(-1),
                "24h" => now.AddHours(-24),
                "7d" => now.AddDays(-7),
                _ => null
            };

            if (string.Equals(timeTag, "Custom", StringComparison.Ordinal))
            {
                if (TryGetCustomLogRange(out var customFrom, out var customTo, out _))
                {
                    filtered = filtered.Where(l => TryExtractLogTimestamp(l, out var ts) && ts >= customFrom && ts <= customTo);
                }
            }
            else if (rangeStart is DateTime cutoff)
            {
                filtered = filtered.Where(l => TryExtractLogTimestamp(l, out var ts) && ts >= cutoff);
            }
        }

        filtered = filterTag switch
        {
            "WarnError" => filtered.Where(l => l.Contains("[Warning]", StringComparison.OrdinalIgnoreCase) ||
                                               l.Contains("[Error]", StringComparison.OrdinalIgnoreCase) ||
                                               l.Contains("[Critical]", StringComparison.OrdinalIgnoreCase)),
            "ConnSec" => filtered.Where(l => l.Contains("Incoming SMB connection", StringComparison.OrdinalIgnoreCase) ||
                                             l.Contains("Disconnected client", StringComparison.OrdinalIgnoreCase) ||
                                             l.Contains("Auth", StringComparison.OrdinalIgnoreCase) ||
                                             l.Contains("Logon", StringComparison.OrdinalIgnoreCase) ||
                                             l.Contains("[SECURITY]", StringComparison.OrdinalIgnoreCase) ||
                                             l.Contains("[SMB:", StringComparison.OrdinalIgnoreCase)),
            "File" => filtered.Where(l => l.Contains("[FILE]", StringComparison.OrdinalIgnoreCase)),
            "System" => filtered.Where(l => !l.Contains("[FILE]", StringComparison.OrdinalIgnoreCase) &&
                                            !l.Contains("Incoming SMB connection", StringComparison.OrdinalIgnoreCase) &&
                                            !l.Contains("Disconnected client", StringComparison.OrdinalIgnoreCase) &&
                                            !l.Contains("[SECURITY]", StringComparison.OrdinalIgnoreCase)),
            _ => filtered
        };

        if (!string.IsNullOrEmpty(search))
        {
            filtered = filtered.Where(l => l.Contains(search, StringComparison.OrdinalIgnoreCase));
        }

        var resultText = string.Join(Environment.NewLine, filtered);
        if (string.IsNullOrEmpty(resultText))
        {
            resultText = "(No matching activity log entries.)";
        }

        if (string.Equals(_lastRenderedLogs, resultText, StringComparison.Ordinal))
        {
            return;
        }

        bool nearBottom = LogsTextBox.VerticalOffset + LogsTextBox.ViewportHeight >= LogsTextBox.ExtentHeight - 24;
        _lastRenderedLogs = resultText;
        LogsTextBox.Text = resultText;
        if (nearBottom)
        {
            LogsTextBox.ScrollToEnd();
        }
    }

    private static string FormatBytes(long bytes)
    {
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double val = Math.Max(0, bytes);
        int idx = 0;
        while (val >= 1024 && idx < units.Length - 1)
        {
            val /= 1024;
            idx++;
        }
        return idx == 0 ? $"{val:0} {units[idx]}" : $"{val:0.0} {units[idx]}";
    }

    private static string FormatRate(double bytesPerSec) => $"{FormatBytes((long)bytesPerSec)}/s";

    private static void EnsureDefaultWindowsStartupPreference()
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RegistryPrefsPath);
            if (key.GetValue(StartupConfiguredValueName) is null)
            {
                SetWindowsStartupEnabled(true);
            }
        }
        catch { }
    }

    private static bool IsWindowsStartupEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RegistryRunPath);
            return key?.GetValue(RunValueName) is not null;
        }
        catch
        {
            return true;
        }
    }

    private static void SetWindowsStartupEnabled(bool enabled)
    {
        try
        {
            using var prefsKey = Registry.CurrentUser.CreateSubKey(RegistryPrefsPath);
            prefsKey.SetValue(StartupConfiguredValueName, 1, RegistryValueKind.DWord);

            using var runKey = Registry.CurrentUser.CreateSubKey(RegistryRunPath);
            if (enabled && !string.IsNullOrEmpty(Environment.ProcessPath))
            {
                runKey.SetValue(RunValueName, $"\"{Environment.ProcessPath}\" --minimized");
            }
            else
            {
                runKey.DeleteValue(RunValueName, throwOnMissingValue: false);
            }
        }
        catch { }
    }

    // --- Activity Logs ---
    private async Task RefreshLogsAsync()
    {
        var (ok, lines, msg) = await _pipe.GetLogsAsync();
        if (!ok)
        {
            if (_lastRenderedLogs != msg)
            {
                _lastRenderedLogs = msg;
                LogsTextBox.Text = msg;
            }
            return;
        }

        _rawLogLines = lines;
        ApplyLogsFilter();
    }

    private void OpenLogsFolderBtn_Click(object sender, RoutedEventArgs e)
    {
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "OpenSMB", "logs");
        Directory.CreateDirectory(dir);
        Process.Start("explorer.exe", dir);
    }

    private async void ExportDiagnosticsBtn_Click(object sender, RoutedEventArgs e)
    {
        using var dialog = new WinForms.SaveFileDialog
        {
            Filter = "ZIP Archive (*.zip)|*.zip",
            FileName = $"OpenSMB-Report-{DateTime.Now:yyyyMMdd-HHmmss}.zip",
            Title = "Save Troubleshooting Report"
        };

        if (dialog.ShowDialog() != WinForms.DialogResult.OK || string.IsNullOrWhiteSpace(dialog.FileName))
        {
            return;
        }

        try
        {
            var tempDir = Path.Combine(Path.GetTempPath(), "OpenSMB_Diag_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);

            try
            {
                var sanitized = ConfigStore.SanitizeForClient(_config);
                var jsonOpts = new JsonSerializerOptions { WriteIndented = true };
                File.WriteAllText(Path.Combine(tempDir, "config-sanitized.json"), JsonSerializer.Serialize(sanitized, jsonOpts));

                if (_lastStatus is not null)
                {
                    File.WriteAllText(Path.Combine(tempDir, "status.json"), JsonSerializer.Serialize(_lastStatus, jsonOpts));
                }

                var logsDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "OpenSMB", "logs");
                if (Directory.Exists(logsDir))
                {
                    var destLogs = Path.Combine(tempDir, "logs");
                    Directory.CreateDirectory(destLogs);
                    foreach (var logFile in Directory.EnumerateFiles(logsDir, "*.log"))
                    {
                        File.Copy(logFile, Path.Combine(destLogs, Path.GetFileName(logFile)), overwrite: true);
                    }
                }

                if (File.Exists(dialog.FileName))
                {
                    File.Delete(dialog.FileName);
                }

                ZipFile.CreateFromDirectory(tempDir, dialog.FileName);
                await ShowInfoAsync("Report Saved", $"Report saved (no passwords included):\n{dialog.FileName}");
            }
            finally
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }
        catch (Exception ex)
        {
            await ShowInfoAsync("Error", $"Could not save report: {ex.Message}");
        }
    }

    // --- Auto-Update Popup & GitHub Updater ---
    private static string? GetSkippedUpdateVersion()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RegistryPrefsPath);
            return key?.GetValue(SkippedVersionValueName)?.ToString();
        }
        catch
        {
            return null;
        }
    }

    private static void SetSkippedUpdateVersion(string version)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RegistryPrefsPath);
            key.SetValue(SkippedVersionValueName, version);
        }
        catch { }
    }

    private async Task CheckUpdateQuietlyAsync()
    {
        try
        {
            var result = await _updater.CheckForUpdateAsync(AppVersion);
            if (!result.IsUpdateAvailable) return;

            _pendingUpdate = result;
            NavAboutLabel.Text = "About (Update Ready)";
            UpdateStatusText.Text = $"A new version ({result.LatestVersion}) is available! Current: {result.CurrentVersion} — {FormatPackageSummary(result)}.";
            InstallUpdateBtn.Visibility = string.IsNullOrWhiteSpace(result.InstallerUrl)
                ? Visibility.Collapsed
                : Visibility.Visible;

            if (string.Equals(GetSkippedUpdateVersion(), result.LatestVersion, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (SetupOverlay.Visibility == Visibility.Visible)
            {
                return;
            }

            ShowUpdateAvailablePopup(result);
        }
        catch
        {
            // Quiet startup check should never interrupt offline users
        }
    }

    private void ShowUpdateAvailablePopup(UpdateCheckResult result)
    {
        var pkgLabel = FormatPackageSummary(result);
        UpdatePopupVersionBadge.Text = result.LatestVersion;
        UpdatePopupMessageText.Text = $"OpenSMB {result.LatestVersion} is available (current: {result.CurrentVersion}). Package: {pkgLabel}. You can update now or skip this version.";
        UpdatePopupNotesText.Text = string.IsNullOrWhiteSpace(result.ReleaseNotes)
            ? "Includes stability, security, and feature improvements."
            : result.ReleaseNotes.Trim();
        UpdateNowBtn.Visibility = string.IsNullOrWhiteSpace(result.InstallerUrl) ? Visibility.Collapsed : Visibility.Visible;
        UpdatePopupProgressBar.Visibility = Visibility.Collapsed;
        UpdatePopupProgressBar.Value = 0;
        UpdateOverlay.Visibility = Visibility.Visible;
    }

    private static string FormatPackageSummary(UpdateCheckResult result)
    {
        if (string.IsNullOrWhiteSpace(result.InstallerFileName)) return "Installer";
        var kind = result.IsSlimPackage ? "Slim" : "Standalone";
        var sizePart = result.InstallerSizeBytes > 0 ? $", {FormatBytes(result.InstallerSizeBytes)}" : string.Empty;
        return $"{result.InstallerFileName} ({kind}{sizePart})";
    }

    private void UpdateSkipBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_pendingUpdate is not null)
        {
            SetSkippedUpdateVersion(_pendingUpdate.LatestVersion);
        }
        UpdateOverlay.Visibility = Visibility.Collapsed;
    }

    private void UpdateLaterBtn_Click(object sender, RoutedEventArgs e)
    {
        UpdateOverlay.Visibility = Visibility.Collapsed;
    }

    private async void UpdateNowBtn_Click(object sender, RoutedEventArgs e)
    {
        await RunInAppUpdateAsync(fromPopup: true);
    }

    private async void CheckUpdateBtn_Click(object sender, RoutedEventArgs e)
    {
        CheckUpdateBtn.IsEnabled = false;
        CheckUpdateBtn.Content = "Checking...";
        UpdateStatusText.Text = "Checking GitHub for the latest release...";
        InstallUpdateBtn.Visibility = Visibility.Collapsed;

        try
        {
            var result = await _updater.CheckForUpdateAsync(AppVersion);
            _pendingUpdate = result;

            if (result.IsUpdateAvailable)
            {
                NavAboutLabel.Text = "About (Update Ready)";
                var pkgLabel = FormatPackageSummary(result);
                var notesPreview = string.IsNullOrWhiteSpace(result.ReleaseNotes)
                    ? string.Empty
                    : $"\n\nRelease Notes:\n{result.ReleaseNotes.Trim()}";
                UpdateStatusText.Text = $"Update available: {result.LatestVersion} (Current: {result.CurrentVersion}) — {pkgLabel}{notesPreview}";
                InstallUpdateBtn.Visibility = string.IsNullOrWhiteSpace(result.InstallerUrl)
                    ? Visibility.Collapsed
                    : Visibility.Visible;
            }
            else
            {
                NavAboutLabel.Text = "About";
                UpdateStatusText.Text = $"You are up to date! ({result.CurrentVersion} is the latest release on GitHub.)";
            }
        }
        catch (Exception ex)
        {
            UpdateStatusText.Text = $"Could not check for updates: {ex.Message}";
        }
        finally
        {
            CheckUpdateBtn.IsEnabled = true;
            CheckUpdateBtn.Content = "Check for Updates";
        }
    }

    private async void InstallUpdateBtn_Click(object sender, RoutedEventArgs e)
    {
        await RunInAppUpdateAsync(fromPopup: false);
    }

    private async Task RunInAppUpdateAsync(bool fromPopup)
    {
        if (_pendingUpdate is null || string.IsNullOrWhiteSpace(_pendingUpdate.InstallerUrl))
        {
            return;
        }

        CheckUpdateBtn.IsEnabled = false;
        InstallUpdateBtn.IsEnabled = false;
        UpdateNowBtn.IsEnabled = false;
        UpdateLaterBtn.IsEnabled = false;
        UpdateSkipBtn.IsEnabled = false;

        var activeBar = fromPopup ? UpdatePopupProgressBar : UpdateProgressBar;
        var activeText = fromPopup ? UpdatePopupMessageText : UpdateStatusText;

        activeBar.Visibility = Visibility.Visible;
        activeBar.Value = 0;
        activeText.Text = $"Downloading OpenSMB {_pendingUpdate.LatestVersion}...";

        try
        {
            var progress = new Progress<double>(pct =>
            {
                activeBar.Value = pct;
                activeText.Text = $"Downloading OpenSMB {_pendingUpdate.LatestVersion}... {pct:0}%";
            });

            var installerPath = await _updater.DownloadAndVerifyInstallerAsync(_pendingUpdate, progress);
            activeText.Text = "Verified! Launching installer...";

            if (!fromPopup)
            {
                if (!await ShowConfirmAsync("Install Update", $"OpenSMB {_pendingUpdate.LatestVersion} is ready.\n\nClose OpenSMB and install now? Your settings, users, and shares will be preserved.", "Install"))
                {
                    return;
                }
            }

            Process.Start(new ProcessStartInfo(installerPath)
            {
                Arguments = "/SILENT /LAUNCH=1",
                UseShellExecute = true
            });

            _allowExit = true;
            _layoutSaveTimer.Stop();
            SaveUiLayoutImmediately();
            if (_trayIcon is not null)
            {
                _trayIcon.Visible = false;
                _trayIcon.Dispose();
            }
            Wpf.Application.Current.Shutdown();
        }
        catch (Exception ex)
        {
            activeText.Text = $"Update failed: {ex.Message}";
            await ShowInfoAsync("Update Error", $"Update failed: {ex.Message}");
        }
        finally
        {
            activeBar.Visibility = Visibility.Collapsed;
            CheckUpdateBtn.IsEnabled = true;
            InstallUpdateBtn.IsEnabled = true;
            UpdateNowBtn.IsEnabled = true;
            UpdateLaterBtn.IsEnabled = true;
            UpdateSkipBtn.IsEnabled = true;
        }
    }

    private void OpenGitHubRepoBtn_Click(object sender, RoutedEventArgs e) => OpenExternalUrl(GitHubRepoUrl);
    private void OpenGitHubReleasesBtn_Click(object sender, RoutedEventArgs e) => OpenExternalUrl(GitHubReleasesUrl);
    private void OpenGitHubIssuesBtn_Click(object sender, RoutedEventArgs e) => OpenExternalUrl(GitHubIssuesUrl);

    private void CaptureDefaultGridWidths()
    {
        foreach (var (key, grid) in GetManagedGrids())
        {
            _defaultGridWidths[key] = grid.Columns
                .Select(c => new ColumnWidthPref(c.Width.Value, c.Width.UnitType))
                .ToList();
        }
    }

    private void RestoreWindowAndGridPreferences()
    {
        var savedBounds = UiLayoutPreferences.LoadWindowBounds(
            MinWidth,
            MinHeight,
            SystemParameters.VirtualScreenLeft,
            SystemParameters.VirtualScreenTop,
            SystemParameters.VirtualScreenWidth,
            SystemParameters.VirtualScreenHeight);

        if (savedBounds is not null)
        {
            Width = savedBounds.Width;
            Height = savedBounds.Height;
            if (savedBounds.Left.HasValue && savedBounds.Top.HasValue)
            {
                WindowStartupLocation = WindowStartupLocation.Manual;
                Left = savedBounds.Left.Value;
                Top = savedBounds.Top.Value;
            }
            if (savedBounds.IsMaximized)
            {
                _preferredWindowState = WindowState.Maximized;
                if (!App.StartMinimized)
                {
                    WindowState = WindowState.Maximized;
                }
            }
        }

        foreach (var (key, grid) in GetManagedGrids())
        {
            UiLayoutPreferences.RestoreGridColumns(key, grid);
        }
    }

    private void AttachGridColumnWidthListeners()
    {
        var widthDescriptor = DependencyPropertyDescriptor.FromProperty(
            System.Windows.Controls.DataGridColumn.WidthProperty,
            typeof(System.Windows.Controls.DataGridColumn));
        if (widthDescriptor is null) return;

        foreach (var (_, grid) in GetManagedGrids())
        {
            foreach (var col in grid.Columns)
            {
                widthDescriptor.AddValueChanged(col, (_, _) => ScheduleUiLayoutSave());
            }
        }
    }

    private void ScheduleUiLayoutSave()
    {
        if (!_layoutReady) return;
        _layoutSaveTimer.Stop();
        _layoutSaveTimer.Start();
    }

    private void SaveUiLayoutImmediately()
    {
        if (WindowState != WindowState.Minimized)
        {
            UiLayoutPreferences.SaveWindowBounds(this);
        }

        foreach (var (key, grid) in GetManagedGrids())
        {
            UiLayoutPreferences.SaveGridColumns(key, grid);
        }
    }

    private void ResetGridColumnsBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.MenuItem item || item.Tag is not string gridKey)
        {
            return;
        }

        var match = GetManagedGrids().FirstOrDefault(x => string.Equals(x.Key, gridKey, StringComparison.Ordinal));
        if (match.Grid is null || !_defaultGridWidths.TryGetValue(gridKey, out var defaults))
        {
            return;
        }

        _layoutReady = false;
        try
        {
            for (int i = 0; i < match.Grid.Columns.Count && i < defaults.Count; i++)
            {
                match.Grid.Columns[i].Width = new System.Windows.Controls.DataGridLength(defaults[i].Value, defaults[i].UnitType);
            }
            UiLayoutPreferences.ClearGridColumns(gridKey);
        }
        finally
        {
            _layoutReady = true;
        }
    }

    private IEnumerable<(string Key, System.Windows.Controls.DataGrid Grid)> GetManagedGrids()
    {
        yield return ("SessionsGrid", SessionsGrid);
        yield return ("OpenFilesGrid", OpenFilesGrid);
        yield return ("SharesGrid", SharesGrid);
        yield return ("UsersGrid", UsersGrid);
        yield return ("GroupsGrid", GroupsGrid);
    }

    private async void DonateComingSoonBtn_Click(object sender, RoutedEventArgs e) =>
        await ShowInfoAsync(
            "Support / Donate — Coming Soon",
            "Thank you for wanting to support OpenSMB!\n\nDirect donation and sponsorship options are currently being finalized and will be enabled in an upcoming release.\n\nIn the meantime, starring the repository or sharing feedback on GitHub helps a lot!");

    private static async void OpenExternalUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            if (Wpf.Application.Current.MainWindow is MainWindow mw)
            {
                await mw.ShowInfoAsync("Error", $"Could not open link: {ex.Message}");
            }
        }
    }
}
