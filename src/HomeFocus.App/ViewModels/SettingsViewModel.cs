using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HomeFocus.App.Localization;
using HomeFocus.App.Services;
using HomeFocus.App.Views;

namespace HomeFocus.App.ViewModels;

public sealed partial class SettingsViewModel : PageViewModel
{
    public IReadOnlyList<Option<int>> IdleOptions { get; } =
        [new("1 min", 1), new("2 min", 2), new("3 min", 3), new("5 min", 5), new("10 min", 10), new("15 min", 15)];

    public IReadOnlyList<Option<string>> ThemeOptions { get; } =
        [new(Loc.T("settings.themeSystem"), "system"), new(Loc.T("settings.themeLight"), "light"), new(Loc.T("settings.themeDark"), "dark")];

    public IReadOnlyList<Option<int>> HourOptions { get; } = Enumerable.Range(0, 24).Select(h => new Option<int>(h.ToString("00"), h)).ToList();
    public IReadOnlyList<Option<int>> MinuteOptions { get; } = Enumerable.Range(0, 12).Select(i => new Option<int>((i * 5).ToString("00"), i * 5)).ToList();

    [ObservableProperty] private bool _updateCheck;
    [ObservableProperty] private string _updateStatus = "";
    [ObservableProperty] private bool _updateAvailable;
    [ObservableProperty] private bool _updateIdle = true;
    public string VersionText { get; } = Loc.F("update.version", UpdateService.Current.ToString(3));

    [ObservableProperty] private bool _sleepEnabled;
    [ObservableProperty] private Option<int>? _sleepHour;
    [ObservableProperty] private Option<int>? _sleepMinute;

    [ObservableProperty] private Option<int>? _idle;
    [ObservableProperty] private Option<string>? _theme;
    [ObservableProperty] private bool _autostart;
    [ObservableProperty] private bool _closeToTray;
    [ObservableProperty] private string _dbPath = "";
    [ObservableProperty] private string _dbInfo = "";
    [ObservableProperty] private string _extensionStatus = "";
    [ObservableProperty] private bool _hasPairedBrowsers;
    public bool HasStoreLink => ExtensionInfo.StoreUrl.Length > 0;
    [ObservableProperty] private bool _showEnableWeb;

    // Phones
    [ObservableProperty] private bool _phoneSyncEnabled;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(PhoneSyncIdle))] private bool _phoneSyncBusy;
    public bool PhoneSyncIdle => !PhoneSyncBusy;
    public bool HasPublicNetwork => PublicNetworkWarning.Length > 0;
    public bool HasNoPhones => Phones.Count == 0;
    [ObservableProperty] private string _phoneSyncStatus = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasPublicNetwork))] private string _publicNetworkWarning = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasNoPhones))] private IReadOnlyList<PhoneRow> _phones = [];
    private bool _phonesHooked;

    // Automatic categories with a local Ollama model
    [ObservableProperty] private bool _aiEnabled;
    [ObservableProperty] private string _aiPosition = "";
    [ObservableProperty] private string _aiUrl = "";
    [ObservableProperty] private IReadOnlyList<string> _aiModels = [];
    [ObservableProperty] private string? _aiModel;
    [ObservableProperty] private string _aiStatus = "";
    [ObservableProperty] private bool _aiBusy;
    [ObservableProperty] private bool _aiRemoteWarning;

    private bool _loading;

    public override void Refresh()
    {
        _loading = true;
        var s = AppServices.Instance;
        var idle = s.Settings.GetInt(SettingKeys.IdleMinutes, 3);
        Idle = IdleOptions.FirstOrDefault(o => o.Value == idle) ?? IdleOptions[2];
        Theme = ThemeOptions.FirstOrDefault(o => o.Value == (s.Settings.Get(SettingKeys.Theme) ?? "system")) ?? ThemeOptions[0];
        Autostart = AutoStart.IsEnabled();
        CloseToTray = s.Settings.GetBool(SettingKeys.CloseToTray, true);
        UpdateCheck = s.Settings.GetBool(SettingKeys.UpdateCheck, true);
        if (s.Updates is { } u) { u.Changed -= OnUpdateChanged; u.Changed += OnUpdateChanged; }
        ReadUpdate();
        SleepEnabled = s.Settings.GetBool(SettingKeys.SleepEnabled, false);
        var sleepAt = s.Settings.GetInt(SettingKeys.SleepMinute, 23 * 60);
        SleepHour = HourOptions[sleepAt / 60 % 24];
        SleepMinute = MinuteOptions.LastOrDefault(o => o.Value <= sleepAt % 60) ?? MinuteOptions[0];
        DbPath = s.Db.Path;
        var size = new FileInfo(s.Db.Path).Exists ? new FileInfo(s.Db.Path).Length : 0;
        if (File.Exists(s.Db.Path + "-wal")) size += new FileInfo(s.Db.Path + "-wal").Length;
        DbInfo = Loc.F("settings.dbInfo", size / 1024.0 / 1024.0);
        RefreshExtension();
        PhoneSyncEnabled = s.Settings.GetBool(SettingKeys.PhoneSync, false);
        if (!_phonesHooked)
        {
            s.PhonesChanged += (_, _) => System.Windows.Application.Current.Dispatcher.BeginInvoke(RefreshPhones);
            _phonesHooked = true;
        }
        RefreshPhones();
        AiEnabled = s.Settings.GetBool(SettingKeys.AiEnabled, false);
        AiPosition = s.Settings.Get(SettingKeys.AiPosition) ?? "";
        AiUrl = AiService.Url;
        AiModel = s.Settings.Get(SettingKeys.AiModel);
        if (AiModel is { Length: > 0 } && !AiModels.Contains(AiModel)) AiModels = [AiModel];
        AiRemoteWarning = !Core.Ai.OllamaClient.IsLocal(AiUrl);
        AiStatus = s.Ai?.Status ?? "";
        if (s.Ai is { } ai) { ai.StatusChanged -= OnAiStatus; ai.StatusChanged += OnAiStatus; }
        _loading = false;
    }

    partial void OnIdleChanged(Option<int>? value)
    {
        if (_loading || value is null) return;
        var s = AppServices.Instance;
        s.Settings.SetInt(SettingKeys.IdleMinutes, value.Value);
        s.Tracking.IdleThreshold = TimeSpan.FromMinutes(value.Value);
    }

    partial void OnThemeChanged(Option<string>? value)
    {
        if (_loading || value is null) return;
        AppServices.Instance.Settings.Set(SettingKeys.Theme, value.Value);
        ThemeManager.Apply(value.Value);
    }

    partial void OnAutostartChanged(bool value)
    {
        if (_loading) return;
        AutoStart.Set(value);
        AppServices.Instance.Settings.SetBool(SettingKeys.Autostart, value);
    }

    partial void OnCloseToTrayChanged(bool value)
    {
        if (!_loading) AppServices.Instance.Settings.SetBool(SettingKeys.CloseToTray, value);
    }

    partial void OnUpdateCheckChanged(bool value) { if (!_loading) AppServices.Instance.Settings.SetBool(SettingKeys.UpdateCheck, value); }

    private void OnUpdateChanged(object? sender, EventArgs e) => ReadUpdate();

    private void ReadUpdate()
    {
        if (AppServices.Instance.Updates is not { } u) return;
        UpdateStatus = u.Status;
        UpdateAvailable = u.Available is not null;
        UpdateIdle = !(u.IsChecking || u.IsInstalling);
    }

    [RelayCommand] private Task CheckUpdates() => AppServices.Instance.Updates?.CheckAsync() ?? Task.CompletedTask;
    [RelayCommand] private Task InstallUpdate() => AppServices.Instance.Updates?.InstallAsync() ?? Task.CompletedTask;

    partial void OnSleepEnabledChanged(bool value) => SaveSleep();
    partial void OnSleepHourChanged(Option<int>? value) => SaveSleep();
    partial void OnSleepMinuteChanged(Option<int>? value) => SaveSleep();

    private void SaveSleep()
    {
        if (_loading || SleepHour is null || SleepMinute is null) return;
        var s = AppServices.Instance;
        s.Settings.SetBool(SettingKeys.SleepEnabled, SleepEnabled);
        s.Settings.SetInt(SettingKeys.SleepMinute, SleepHour.Value * 60 + SleepMinute.Value);
        s.Sleep?.Reload();
    }

    public override void OnTimer()
    {
        RefreshExtension();
        RefreshPhones();
    }

    private void RefreshPhones()
    {
        var s = AppServices.Instance;
        Phones = s.Devices.GetAll()
            .Where(d => d.Kind != HomeFocus.Core.Data.DeviceKind.Pc && !d.Revoked)
            .Select(d => new PhoneRow(this, d.Id, d.Name, d.LastSyncUtc is { } t
                ? Loc.F("phones.lastSync", Format.Ago(t.ToLocalTime()))
                : Loc.T("phones.neverSynced")))
            .ToList();
        PhoneSyncStatus = !PhoneSyncEnabled ? Loc.T("phones.statusOff")
            : s.PhoneSync is not { IsListening: true } ? Loc.F("phones.statusPortBusy", HomeFocus.Core.Sync.PhoneSyncServer.DefaultPort)
            : Loc.F("phones.statusOn", HomeFocus.Core.Sync.PhoneSyncServer.DefaultPort);
        var pub = PhoneSyncEnabled ? NetworkProfile.PublicNetworks() : [];
        PublicNetworkWarning = pub.Count > 0 ? Loc.F("phones.publicNetwork", string.Join(", ", pub)) : "";
    }

    partial void OnPhoneSyncEnabledChanged(bool value)
    {
        if (_loading) return;
        _ = value ? EnablePhoneSync() : DisablePhoneSync();
    }

    private async Task EnablePhoneSync()
    {
        var s = AppServices.Instance;
        PhoneSyncBusy = true;
        try
        {
            if (!SyncFirewall.Exists())
            {
                if (!MessageDialog.Show(Loc.T("phones.firewallTitle"), Loc.T("phones.firewallText"), Loc.T("phones.firewallAllow"), Loc.T("common.cancel"))
                    || !await SyncFirewall.AddAsync())
                {
                    SetPhoneSync(false);
                    MessageDialog.Show(Loc.T("phones.firewallTitle"), Loc.T("phones.firewallFailed"), null, Loc.T("common.close"));
                    return;
                }
            }
            s.Settings.SetBool(SettingKeys.PhoneSync, true);
            s.StartPhoneSync();
        }
        finally
        {
            PhoneSyncBusy = false;
            RefreshPhones();
        }
    }

    private Task DisablePhoneSync()
    {
        // The firewall rule stays: nothing listens while sync is off, and removing it would ask for UAC again.
        var s = AppServices.Instance;
        s.Settings.SetBool(SettingKeys.PhoneSync, false);
        s.StopPhoneSync();
        RefreshPhones();
        return Task.CompletedTask;
    }

    private void SetPhoneSync(bool value)
    {
        _loading = true;
        PhoneSyncEnabled = value;
        _loading = false;
    }

    [RelayCommand]
    private void AddPhone()
    {
        if (AppServices.Instance.PhoneSync is not { IsListening: true }) return;
        PairPhoneDialog.ShowFor(System.Windows.Application.Current.MainWindow);
        RefreshPhones();
    }

    [RelayCommand]
    private void OpenNetworkSettings() => Process.Start(new ProcessStartInfo("ms-settings:network-status") { UseShellExecute = true });

    internal void Unpair(PhoneRow row)
    {
        if (!MessageDialog.Show(Loc.F("phones.unpairTitle", row.Name), Loc.T("phones.unpairText"), Loc.T("phones.unpair"), Loc.T("common.cancel"),
                danger: true))
            return;
        AppServices.Instance.Devices.Revoke(row.Id);
        RefreshPhones();
    }

    private void RefreshExtension()
    {
        var s = AppServices.Instance;
        var connected = s.Browser.ConnectedBrowsers();
        HasPairedBrowsers = s.Pairing.Count > 0;
        ShowEnableWeb = HasStoreLink && !HasPairedBrowsers;
        ExtensionStatus = s.Bridge is not { IsListening: true } ? Loc.T("settings.extPortBusy")
            : connected.Count > 0 ? Loc.F("settings.extConnected", string.Join(", ", connected.Select(BrowserName)))
            : HasPairedBrowsers ? Loc.T("settings.extPairedOffline")
            : Loc.T("settings.extNone");
    }

    private static string BrowserName(string process) => process switch
    {
        "msedge.exe" => "Edge", "brave.exe" => "Brave", "opera.exe" => "Opera", "vivaldi.exe" => "Vivaldi", _ => "Chrome",
    };

    [RelayCommand]
    private void GetExtension() => WebTracking.OpenStore();

    [RelayCommand]
    private void DisconnectBrowsers()
    {
        if (!MessageDialog.Show(Loc.T("settings.extDisconnectTitle"), Loc.T("settings.extDisconnectText"),
                Loc.T("settings.extDisconnect"), Loc.T("common.cancel")))
            return;
        AppServices.Instance.Pairing.RevokeAll();
        RefreshExtension();
    }

    private void OnAiStatus(object? sender, EventArgs e) =>
        System.Windows.Application.Current.Dispatcher.BeginInvoke(() => AiStatus = AppServices.Instance.Ai?.Status ?? "");

    partial void OnAiEnabledChanged(bool value) { if (!_loading) AppServices.Instance.Settings.SetBool(SettingKeys.AiEnabled, value); }
    partial void OnAiPositionChanged(string value) { if (!_loading) AppServices.Instance.Settings.Set(SettingKeys.AiPosition, value.Trim()); }
    partial void OnAiModelChanged(string? value) { if (!_loading && value is not null) AppServices.Instance.Settings.Set(SettingKeys.AiModel, value); }

    partial void OnAiUrlChanged(string value)
    {
        AiRemoteWarning = !Core.Ai.OllamaClient.IsLocal(value);
        if (!_loading) AppServices.Instance.Settings.Set(SettingKeys.AiUrl, value.Trim());
    }

    /// <summary>Checks the Ollama server and fills the model list.</summary>
    [RelayCommand]
    private async Task AiConnect()
    {
        if (AppServices.Instance.Ai is not { } ai) return;
        AiBusy = true;
        try
        {
            var models = await ai.ListModelsAsync(AiUrl);
            var keep = AiModel;
            AiModels = models;
            AiModel = models.Contains(keep ?? "") ? keep : models.FirstOrDefault();
            AiStatus = models.Count > 0 ? Loc.F("ai.connected", models.Count) : Loc.T("ai.noModels");
        }
        catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or TaskCanceledException or ArgumentException)
        {
            AiStatus = Loc.F("ai.statusError", ex.Message);
        }
        finally
        {
            AiBusy = false;
        }
    }

    /// <summary>Categorizes uncategorized apps and websites right away.</summary>
    [RelayCommand]
    private async Task AiRunNow()
    {
        if (AppServices.Instance.Ai is not { } ai) return;
        if (!AiService.IsConfigured(out _, out _))
        {
            AiStatus = Loc.T("ai.needSetup");
            return;
        }
        AiBusy = true;
        AiStatus = Loc.T("ai.running");
        try { await ai.RunAsync(manual: true); }
        finally { AiBusy = false; }
    }

    [RelayCommand]
    private void OpenFolder() => Process.Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { "/select," + DbPath } });

    [RelayCommand]
    private void ExportAll() =>
        ExportHelper.ExportCsv(new DateOnly(2000, 1, 1), DateOnly.FromDateTime(DateTime.Now).AddDays(1), "homefocus-all.csv");

    [RelayCommand]
    private void DeleteHistory()
    {
        if (!MessageDialog.Show(Loc.T("settings.clearTitle"), Loc.T("settings.clearConfirm"),
                Loc.T("settings.clearAction"), Loc.T("common.cancel"), danger: true))
            return;
        AppServices.Instance.Activities.DeleteAll();
        Refresh();
    }
}
