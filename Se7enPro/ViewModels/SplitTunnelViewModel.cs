using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Se7enPro.Models;
using Se7enPro.Services;

namespace Se7enPro.ViewModels;

public sealed partial class SplitTunnelViewModel : PageViewModelBase
{
    private readonly ISettingsService _settingsService;
    private readonly ITunManager _tun;
    private readonly ITunnelCoreManager _tunnel;

    private bool _suppressPersist;
    private bool _suppressTunSideEffects;
    private bool _loading;

    public override string Title => Loc.T("splitTunnelTitle", "Split Tunnel");
    public override string Route => "split";
    public override string Icon => "CallSplit";

    protected override void OnLocaleChanged()
    {
        base.OnLocaleChanged();
        if (_suppressPersist || _loading) return;
        LoadProfiles(SelectedProfile?.Id);
        ApplyAppFilter();
        OnPropertyChanged(nameof(DefaultOutbounds));
        OnPropertyChanged(nameof(RuleKinds));
    }

    public SplitTunnelViewModel(
        ISettingsService settingsService,
        ITunManager tun,
        ITunnelCoreManager tunnel)
    {
        _settingsService = settingsService;
        _tun = tun;
        _tunnel = tunnel;

        var s = _settingsService.Settings;
        _splitTunnelEnabled = s.SplitTunnelEnabled;
        _systemWideEnabled = AdminElevation.IsAdministrator() && s.SystemWideTunneling;

        LoadProfiles();

        _settingsService.SettingsChanged += OnSettingsServiceChanged;
        _tun.StateChanged += OnTunStateChanged;
        _tunnel.StateChanged += OnTunnelStateChanged;
    }

    public ObservableCollection<SplitProfileItem> Profiles { get; } = new();

    [ObservableProperty] private SplitProfileItem? _selectedProfile;

    partial void OnSelectedProfileChanged(SplitProfileItem? value)
    {
        if (_loading || value is null) return;

        if (IsConnected)
        {
            _ = SwitchProfileAsync(value);
            return;
        }

        ApplyProfileSelection(value);
    }

    private bool IsConnected =>
        _tunnel.State is ConnectionState.Connected or ConnectionState.Connecting;

    private async Task SwitchProfileAsync(SplitProfileItem target)
    {
        var name = target.Name;

        if (await Ui.ConfirmAsync(
                Loc.Of("Apply new routing?"),
                string.Format(
                    Loc.Of("Switch to \u201c{0}\u201d and reconnect so the new routing takes effect?\n\nThe tunnel will drop for a moment."),
                    name)))
        {
            ApplyProfileSelection(target);
            try
            {
                await _tunnel.RestartAsync();
            }
            catch
            {

            }

            return;
        }

        _loading = true;
        try
        {
            SelectedProfile = Profiles.FirstOrDefault(p => string.Equals(p.Id, _appliedProfileId, StringComparison.Ordinal))
                              ?? Profiles.FirstOrDefault();
        }
        finally
        {
            _loading = false;
        }
    }

    private string _appliedProfileId = "";

    private void ApplyProfileSelection(SplitProfileItem target)
    {
        _suppressPersist = true;
        try
        {
            SplitTunnelProfileStore.SetActive(_settingsService.Settings, target.Id);
            _appliedProfileId = target.Id;
        }
        finally
        {
            _suppressPersist = false;
        }

        _settingsService.Save();
        ReloadActiveProfile();
        ApplyAppFilter();
        RefreshStatus();
    }

    public bool HasProfiles => Profiles.Count > 0;
    public bool HasNoProfiles => Profiles.Count == 0;
    public SplitTunnelProfile? ActiveProfile =>
        SelectedProfile is null ? null : FindProfile(SelectedProfile.Id);

    [ObservableProperty] private bool _isNewProfileOpen;
    [ObservableProperty] private string _newProfileName = "";

    [ObservableProperty] private string _profileError = "";

    [RelayCommand]
    private void ToggleNewProfile()
    {
        IsNewProfileOpen = !IsNewProfileOpen;
        ProfileError = "";
        if (!IsNewProfileOpen) NewProfileName = "";
    }

    [RelayCommand]
    private void CreateProfile()
    {
        var name = (NewProfileName ?? "").Trim();
        if (name.Length == 0)
        {

            ProfileError = Loc.Of("Enter a profile name first.");
            return;
        }

        if (_settingsService.Settings.SplitTunnelProfiles.Count >= SplitTunnelProfileStore.MaxProfiles)
        {
            ProfileError = string.Format(
                Loc.Of("Profile limit reached ({0})."),
                SplitTunnelProfileStore.MaxProfiles);
            return;
        }

        var created = SplitTunnelProfileStore.CreateProfile(_settingsService.Settings, name);
        if (created is null)
        {
            ProfileError = Loc.Of("Enter a profile name first.");
            return;
        }

        ProfileError = "";
        SplitTunnelProfileStore.SetActive(_settingsService.Settings, created.Id);
        _settingsService.Save();
        NewProfileName = "";
        IsNewProfileOpen = false;
        LoadProfiles(created.Id);
        RefreshStatus();
    }

    partial void OnNewProfileNameChanged(string value)
    {
        if (ProfileError.Length > 0) ProfileError = "";
    }

    [RelayCommand]
    private async Task DeleteProfile()
    {
        var current = ActiveProfile;
        if (current is null) return;

        if (!await Ui.ConfirmAsync(
                Loc.Of("Delete profile"),
                string.Format(Loc.Of("Delete “{0}” and its routing rules?"), current.Name)))
        {
            return;
        }

        SplitTunnelProfileStore.DeleteProfile(_settingsService.Settings, current.Id);
        _settingsService.Save();
        LoadProfiles();
        RefreshStatus();
    }

    [ObservableProperty] private bool _isRenamingProfile;
    [ObservableProperty] private string _renameText = "";

    [RelayCommand]
    private void BeginRename()
    {
        var current = ActiveProfile;
        if (current is null) return;
        RenameText = current.Name;
        IsRenamingProfile = true;
    }

    [RelayCommand]
    private void CommitRename()
    {
        var current = ActiveProfile;
        IsRenamingProfile = false;
        if (current is null) return;

        if ((RenameText ?? "").Trim().Length == 0)
        {
            RenameText = current.Name;
            return;
        }

        if (!SplitTunnelProfileStore.Rename(_settingsService.Settings, current, RenameText)) return;

        _settingsService.Save();
        LoadProfiles(current.Id);
    }

    [RelayCommand]
    private void CancelRename() => IsRenamingProfile = false;

    public IReadOnlyList<SplitOutboundOption> DefaultOutbounds { get; } = new[]
    {
        new SplitOutboundOption(SplitOutbound.Proxy, "All via VPN", "ShieldCheckOutline"),
        new SplitOutboundOption(SplitOutbound.Direct, "All Direct", "Earth"),
        new SplitOutboundOption(SplitOutbound.Block, "Block All", "BlockHelper"),
    };

    public string DefaultOutbound
    {
        get => ActiveProfile?.DefaultOutbound ?? SplitOutbound.Proxy;
        set
        {
            var current = ActiveProfile;
            if (current is null) return;
            var normalized = SplitOutbound.Normalize(value);
            if (string.Equals(current.DefaultOutbound, normalized, StringComparison.Ordinal)) return;

            current.DefaultOutbound = normalized;
            if (SelectedProfile is not null)
            {
                SelectedProfile.DefaultOutbound = normalized;
            }
            SplitTunnelProfileStore.Touch();
            Persist();
            OnPropertyChanged();
            OnPropertyChanged(nameof(DefaultOutboundLabel));
            OnPropertyChanged(nameof(DefaultOutboundText));
            OnPropertyChanged(nameof(DefaultOutboundDescription));
            OnPropertyChanged(nameof(ShowBypassTab));
            OnPropertyChanged(nameof(ShowTunnelTab));
            OnPropertyChanged(nameof(ShowBlockTab));

            EnsureActiveModeVisible();
            ApplyAppFilter();
        }
    }

    public bool ShowBypassTab => DefaultOutbound != SplitOutbound.Direct;
    public bool ShowTunnelTab => DefaultOutbound != SplitOutbound.Proxy;
    public bool ShowBlockTab => DefaultOutbound != SplitOutbound.Block;

    private void EnsureActiveModeVisible()
    {
        if (DefaultOutbound == SplitOutbound.Proxy && ActiveMode == SplitRouteAction.Tunnel)
            SelectMode(SplitRouteAction.Bypass);
        else if (DefaultOutbound == SplitOutbound.Direct && ActiveMode == SplitRouteAction.Bypass)
            SelectMode(SplitRouteAction.Tunnel);
        else if (DefaultOutbound == SplitOutbound.Block && ActiveMode == SplitRouteAction.Block)
            SelectMode(SplitRouteAction.Tunnel);
    }

    private string NextVisibleMode(string currentAction) => DefaultOutbound switch
    {
        SplitOutbound.Proxy => currentAction == SplitRouteAction.Bypass ? SplitRouteAction.Block : SplitRouteAction.Bypass,
        SplitOutbound.Direct => currentAction == SplitRouteAction.Tunnel ? SplitRouteAction.Block : SplitRouteAction.Tunnel,
        _ => currentAction == SplitRouteAction.Bypass ? SplitRouteAction.Tunnel : SplitRouteAction.Bypass,
    };

    public string DefaultOutboundLabel => DefaultOutbound switch
    {
        SplitOutbound.Direct => Loc.Of("Direct"),
        SplitOutbound.Block => Loc.Of("Block"),
        _ => Loc.Of("Proxy"),
    };

    public string DefaultOutboundText =>
        string.Format(Loc.Of("Rest: {0}"), DefaultOutboundLabel);

    public string DefaultOutboundDescription => DefaultOutbound switch
    {
        SplitOutbound.Direct => Loc.Of("Apps & sites not listed below connect directly (no VPN)."),
        SplitOutbound.Block => Loc.Of("Apps & sites not listed below are blocked."),
        _ => Loc.Of("Apps & sites not listed below use the VPN."),
    };

    [RelayCommand]
    private void SetDefaultOutbound(string? key) => DefaultOutbound = key ?? SplitOutbound.Proxy;

    [ObservableProperty] private string _activeMode = SplitRouteAction.Bypass;

    public bool IsBypassMode => ActiveMode == SplitRouteAction.Bypass;
    public bool IsTunnelMode => ActiveMode == SplitRouteAction.Tunnel;
    public bool IsBlockMode => ActiveMode == SplitRouteAction.Block;

    public object ActiveModeBrush => ActiveMode switch
    {
        SplitRouteAction.Bypass => BrushBypass,
        SplitRouteAction.Block => BrushBlock,
        _ => BrushTunnel,
    };

    public string ActiveModeShortLabel => ActiveMode switch
    {
        SplitRouteAction.Bypass => Loc.Of("Direct"),
        SplitRouteAction.Block => Loc.Of("Block"),
        _ => Loc.Of("VPN"),
    };

    public string QuickAddButtonText => "+ " + ActiveModeShortLabel;

    public string ActiveModeEmptyHint => ActiveMode switch
    {
        SplitRouteAction.Bypass => Loc.Of("No Direct rules yet. Type a site above or click + Direct on an app."),
        SplitRouteAction.Block => Loc.Of("No blocked rules yet. Type a site above or click + Block on an app."),
        _ => Loc.Of("No VPN rules yet. Type a site above or click + VPN on an app."),
    };

    public string AddingToModeText => string.Format(Loc.Of("Adding to: {0}"), ActiveModeHeader);

    private static readonly object BrushBypass = Ui.FrozenBrush("#F59E0B");
    private static readonly object BrushTunnel = Ui.FrozenBrush("#00D4FF");
    private static readonly object BrushBlock = Ui.FrozenBrush("#EF4444");

    [RelayCommand]
    private void SelectMode(string? mode)
    {
        ActiveMode = SplitTunnelProfileStore.NormalizeAction(mode);
        OnPropertyChanged(nameof(IsBypassMode));
        OnPropertyChanged(nameof(IsTunnelMode));
        OnPropertyChanged(nameof(IsBlockMode));
        OnPropertyChanged(nameof(ActiveModeBrush));
        OnPropertyChanged(nameof(ActiveModeShortLabel));
        OnPropertyChanged(nameof(QuickAddButtonText));
        OnPropertyChanged(nameof(ActiveModeEmptyHint));
        OnPropertyChanged(nameof(AddingToModeText));
        OnPropertyChanged(nameof(TypedAppPreview));
        RefreshColumns();
        OnPropertyChanged(nameof(ActiveModeEmpty));
    }

    public ObservableCollection<SplitRuleRow> BypassRows { get; } = new();
    public ObservableCollection<SplitRuleRow> TunnelRows { get; } = new();
    public ObservableCollection<SplitRuleRow> BlockRows { get; } = new();

    public int BypassCount => BypassRows.Count;
    public int TunnelCount => TunnelRows.Count;
    public int BlockCount => BlockRows.Count;

    public string BypassCountText => BypassRows.Count.ToString();
    public string TunnelCountText => TunnelRows.Count.ToString();
    public string BlockCountText => BlockRows.Count.ToString();

    public bool HasBypass => BypassRows.Count > 0;
    public bool HasTunnel => TunnelRows.Count > 0;
    public bool HasBlock => BlockRows.Count > 0;

    public bool ActiveModeEmpty => ActiveMode switch
    {
        SplitRouteAction.Bypass => !HasBypass,
        SplitRouteAction.Block => !HasBlock,
        _ => !HasTunnel,
    };

    public string ActiveModeHeader => ActiveMode switch
    {
        SplitRouteAction.Bypass => Loc.Of("Bypass VPN (Direct)"),
        SplitRouteAction.Block => Loc.Of("Block"),
        _ => Loc.Of("Through VPN"),
    };

    public string ActiveModeCaption => ActiveMode switch
    {
        SplitRouteAction.Bypass => Loc.Of("Connects directly without VPN"),
        SplitRouteAction.Block => Loc.Of("Blocked from accessing the network"),
        _ => Loc.Of("Always routed through VPN"),
    };

    private void RefreshColumns()
    {
        OnPropertyChanged(nameof(BypassCount));
        OnPropertyChanged(nameof(TunnelCount));
        OnPropertyChanged(nameof(BlockCount));
        OnPropertyChanged(nameof(BypassCountText));
        OnPropertyChanged(nameof(TunnelCountText));
        OnPropertyChanged(nameof(BlockCountText));
        OnPropertyChanged(nameof(HasBypass));
        OnPropertyChanged(nameof(HasTunnel));
        OnPropertyChanged(nameof(HasBlock));
        OnPropertyChanged(nameof(ActiveModeEmpty));
        OnPropertyChanged(nameof(ActiveModeHeader));
        OnPropertyChanged(nameof(ActiveModeCaption));
        OnPropertyChanged(nameof(ActiveModeBrush));
        OnPropertyChanged(nameof(ActiveModeShortLabel));
        OnPropertyChanged(nameof(QuickAddButtonText));
        OnPropertyChanged(nameof(ActiveModeEmptyHint));
        OnPropertyChanged(nameof(AddingToModeText));
        OnPropertyChanged(nameof(RuleCountText));
        OnPropertyChanged(nameof(StatusText));
    }

    public string RuleCountText
    {
        get
        {
            var total = BypassRows.Count + TunnelRows.Count + BlockRows.Count;
            return string.Format(Loc.Of("{0} rules"), total);
        }
    }

    private List<SplitAppOption> _allApps = new();
    private bool _appsLoaded;

    public ObservableCollection<SplitAppOption> FilteredApps { get; } = new();

    [ObservableProperty] private string _appSearch = "";

    public bool HasAppSearch => !string.IsNullOrEmpty(AppSearch);

    partial void OnAppSearchChanged(string value)
    {
        OnPropertyChanged(nameof(HasAppSearch));
        if (!_appsLoaded && !IsScanningApps)
        {
            _ = LoadAppsOnOpenAsync();
        }
        ApplyAppFilter();
    }

    [RelayCommand]
    private void ClearAppSearch() => AppSearch = "";

    [ObservableProperty] private bool _isScanningApps;

    public async Task LoadAppsOnOpenAsync()
    {
        if (_appsLoaded || IsScanningApps) return;
        await EnsureAppsLoadedAsync();
        ApplyAppFilter();
        ReloadActiveProfile();
    }

    [RelayCommand]
    private async Task RefreshApps()
    {
        InstalledAppsProvider.Invalidate();
        _appsLoaded = false;
        _allApps = new List<SplitAppOption>();
        await EnsureAppsLoadedAsync();
        ApplyAppFilter();
        ReloadActiveProfile();
    }

    [RelayCommand]
    private void BrowseApp()
    {
        var profile = ActiveProfile;
        if (profile is null) return;

        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = Loc.Of("Choose an application"),
            Filter = Loc.Of("Applications (*.exe)|*.exe"),
            CheckFileExists = true,
            Multiselect = true,
        };

        var owner = System.Windows.Application.Current?.MainWindow;
        var ok = owner is not null ? dialog.ShowDialog(owner) : dialog.ShowDialog();
        if (ok != true) return;

        foreach (var filePath in dialog.FileNames)
        {
            if (string.IsNullOrWhiteSpace(filePath)) continue;
            var display = System.IO.Path.GetFileNameWithoutExtension(filePath);
            SplitTunnelProfileStore.SetApplication(profile, SplitTargetKind.App, filePath, ActiveMode, display);
        }

        Persist();
        ReloadActiveProfile();
        ApplyAppFilter();
    }

    private async Task EnsureAppsLoadedAsync()
    {
        if (_appsLoaded) return;

        IsScanningApps = true;
        try
        {

            var cached = InstalledAppsProvider.CachedApps;
            var installed = cached.Count > 0
                ? cached.ToList()
                : await InstalledAppsProvider.LoadAsync();
            var existing = ActiveProfile;
            var assigned = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (existing is not null)
            {
                foreach (var row in BuildRows(existing.Block, SplitRouteAction.Block)) assigned[row.Key] = SplitRouteAction.Block;
                foreach (var row in BuildRows(existing.Tunnel, SplitRouteAction.Tunnel)) assigned[row.Key] = SplitRouteAction.Tunnel;
                foreach (var row in BuildRows(existing.Bypass, SplitRouteAction.Bypass)) assigned[row.Key] = SplitRouteAction.Bypass;
            }

            _allApps = installed
                .Select(app => new SplitAppOption(app.Name, app.ExePath, app.FileName, app.Icon, app.IsRunning))
                .ToList();

            foreach (var app in _allApps)
            {
                if (assigned.TryGetValue("app\u0001" + app.ExePath, out var action)
                    || assigned.TryGetValue("path\u0001" + app.ExePath, out action)
                    || assigned.TryGetValue("process\u0001" + app.FileName, out action))
                {
                    app.Mode = action;
                }
            }

            _appsLoaded = true;
        }
        finally
        {
            IsScanningApps = false;
        }
    }

    private void ApplyAppFilter()
    {
        var needle = (AppSearch ?? "").Trim();
        var profile = ActiveProfile;
        var ownership = BuildOwnershipMap(profile);

        FilteredApps.Clear();

        if (needle.Length > 0)
        {

            var scored = new List<(SplitAppOption App, int Rank)>();
            foreach (var app in _allApps)
            {
                var rank = app.MatchRank(needle);
                if (rank < 0) continue;
                scored.Add((app, rank));
            }

            scored.Sort(static (a, b) =>
            {
                var c = a.Rank.CompareTo(b.Rank);
                return c != 0 ? c : string.Compare(a.App.Name, b.App.Name, StringComparison.CurrentCultureIgnoreCase);
            });

            foreach (var (app, _) in scored)
            {
                app.Mode = ResolveOwnedMode(ownership, app);
                FilteredApps.Add(app);
                if (FilteredApps.Count >= 200) break;
            }
        }
        else
        {
            foreach (var app in _allApps)
            {
                app.Mode = ResolveOwnedMode(ownership, app);
                FilteredApps.Add(app);
                if (FilteredApps.Count >= 200) break;
            }
        }

        OnPropertyChanged(nameof(NoFilteredApps));
        OnPropertyChanged(nameof(CanAddTypedApp));
        OnPropertyChanged(nameof(TypedAppPreview));
    }

    private static string ResolveOwnedMode(Dictionary<string, string> ownership, SplitAppOption app)
    {
        if (ownership.TryGetValue(app.ExePath, out var action)) return action;
        if (ownership.TryGetValue(app.FileName, out action)) return action;
        return "";
    }

    public bool NoFilteredApps => FilteredApps.Count == 0;

    public bool CanAddTypedApp
    {
        get
        {
            var typed = NormalizeTypedApp();
            if (typed.Length == 0) return false;
            return !_allApps.Any(a =>
                string.Equals(a.FileName, typed, StringComparison.OrdinalIgnoreCase)
                || string.Equals(a.Name, typed.TrimEnd('.'), StringComparison.OrdinalIgnoreCase));
        }
    }

    public string TypedAppPreview
    {
        get
        {
            var typed = NormalizeTypedApp();
            return typed.Length == 0
                ? ""
                : string.Format(Loc.Of("Add “{0}” to {1}"), typed, ActiveModeHeader);
        }
    }

    private string NormalizeTypedApp()
    {
        var raw = (AppSearch ?? "").Trim().Trim('"');
        if (raw.Length < 2) return "";
        if (raw.Contains('\\') || raw.Contains('/')) return raw;
        return raw.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? raw : raw + ".exe";
    }

    [RelayCommand]
    private void AddTypedApp()
    {
        var profile = ActiveProfile;
        if (profile is null) return;

        var typed = NormalizeTypedApp();
        if (typed.Length == 0) return;

        var kind = typed.Contains('\\') || typed.Contains('/')
            ? SplitTargetKind.ProcessPath
            : SplitTargetKind.Process;

        SplitTunnelProfileStore.SetApplication(profile, kind, typed, ActiveMode, typed);
        Persist();
        AppSearch = "";
        ReloadActiveProfile();
        ApplyAppFilter();
    }

    private static Dictionary<string, string> BuildOwnershipMap(SplitTunnelProfile? profile)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (profile is null) return map;

        static void AddRules(Dictionary<string, string> target, IEnumerable<SplitTunnelRule> rules, string action)
        {
            foreach (var rule in rules)
            {
                if (rule is null || string.IsNullOrWhiteSpace(rule.Value)) continue;
                var normKind = SplitTargetKind.Normalize(rule.Kind);
                if (normKind is SplitTargetKind.App or SplitTargetKind.ProcessPath or SplitTargetKind.Process)
                {
                    target[rule.Value] = action;
                }
            }
        }

        AddRules(map, profile.Block, SplitRouteAction.Block);
        AddRules(map, profile.Tunnel, SplitRouteAction.Tunnel);
        AddRules(map, profile.Bypass, SplitRouteAction.Bypass);
        return map;
    }

    [RelayCommand]
    private void AssignApp(SplitAppOption? app) => AssignAppToMode(app, ActiveMode);

    [RelayCommand]
    private void CycleAppMode(SplitAppOption? app)
    {
        if (app is null) return;
        AssignAppToMode(app, NextVisibleMode(app.Mode));
    }

    [RelayCommand]
    private void RemoveAppAssignment(SplitAppOption? app)
    {
        var profile = ActiveProfile;
        if (app is null || profile is null) return;

        var removed = SplitTunnelProfileStore.RemoveValue(profile, SplitTargetKind.App, app.ExePath)
                      | SplitTunnelProfileStore.RemoveValue(profile, SplitTargetKind.ProcessPath, app.ExePath)
                      | SplitTunnelProfileStore.RemoveValue(profile, SplitTargetKind.Process, app.FileName);

        if (!removed) return;

        app.Mode = "";
        Persist();
        ReloadActiveProfile();
        ApplyAppFilter();
    }

    [RelayCommand]
    private void AssignAppBypass(SplitAppOption? app) => AssignAppToMode(app, SplitRouteAction.Bypass);

    [RelayCommand]
    private void AssignAppTunnel(SplitAppOption? app) => AssignAppToMode(app, SplitRouteAction.Tunnel);

    [RelayCommand]
    private void AssignAppBlock(SplitAppOption? app) => AssignAppToMode(app, SplitRouteAction.Block);

    private void AssignAppToMode(SplitAppOption? app, string mode)
    {
        var profile = ActiveProfile;
        if (profile is null || app is null) return;

        SplitTunnelProfileStore.SetApplication(profile, SplitTargetKind.App, app.ExePath, mode, app.Name);
        Persist();

        app.Mode = mode;
        ReloadActiveProfile();
        ApplyAppFilter();
    }

    [ObservableProperty] private bool _isCustomRuleOpen;
    [ObservableProperty] private bool _useAdvancedRuleKind;
    [ObservableProperty] private string _customRuleValue = "";
    [ObservableProperty] private string _customRuleKind = SplitTargetKind.Domain;
    [ObservableProperty] private string _customRuleError = "";

    partial void OnCustomRuleValueChanged(string value)
    {
        if (CustomRuleError.Length > 0) CustomRuleError = "";
    }

    partial void OnUseAdvancedRuleKindChanged(bool value)
    {
        CustomRuleError = "";
        OnPropertyChanged(nameof(CustomRuleHint));
        OnPropertyChanged(nameof(CustomRuleHelp));
    }

    [RelayCommand]
    private void ToggleAdvancedRuleKind() => UseAdvancedRuleKind = !UseAdvancedRuleKind;

    [RelayCommand]
    private void OpenCustomRule()
    {
        CustomRuleValue = "";
        CustomRuleError = "";
        IsCustomRuleOpen = true;
    }

    [RelayCommand]
    private void CloseCustomRule() => IsCustomRuleOpen = false;

    [RelayCommand]
    private void AddCustomRule()
    {
        var profile = ActiveProfile;
        if (profile is null) return;

        var raw = (CustomRuleValue ?? "").Trim();
        if (raw.Length == 0)
        {
            CustomRuleError = Loc.Of("Enter a value first.");
            return;
        }

        if (!UseAdvancedRuleKind)
        {
            var cleaned = raw;
            if (cleaned.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                || cleaned.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                if (Uri.TryCreate(cleaned, UriKind.Absolute, out var uri) && !string.IsNullOrWhiteSpace(uri.Host))
                {
                    cleaned = uri.Host;
                }
                else
                {
                    var schemeEnd = cleaned.IndexOf("://", StringComparison.Ordinal);
                    cleaned = cleaned[(schemeEnd + 3)..];
                    var slash = cleaned.IndexOf('/');
                    if (slash >= 0) cleaned = cleaned[..slash];
                }
            }
            else if (!cleaned.Contains('\\') && !cleaned.Contains(':') && cleaned.Contains('/'))
            {
                var slash = cleaned.IndexOf('/');
                var afterSlash = cleaned[(slash + 1)..];
                if (!int.TryParse(afterSlash, out _))
                {
                    cleaned = cleaned[..slash];
                }
            }

            string autoKind;
            if (SplitTunnelProfileStore.NormalizeValue(SplitTargetKind.Ip, cleaned).Length > 0)
                autoKind = SplitTargetKind.Ip;
            else if (cleaned.Contains('\\') || cleaned.Contains('/'))
                autoKind = SplitTargetKind.ProcessPath;
            else if (cleaned.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                autoKind = SplitTargetKind.Process;
            else
                autoKind = SplitTargetKind.Domain;

            var autoVal = SplitTunnelProfileStore.NormalizeValue(autoKind, cleaned);
            if (autoVal.Length == 0)
            {
                CustomRuleError = Loc.Of("Enter a valid domain (e.g. youtube.com), IP, or app.exe.");
                return;
            }

            var autoResult = SplitTunnelProfileStore.SetApplication(profile, autoKind, autoVal, ActiveMode);
            Persist();
            CustomRuleError = autoResult switch
            {
                SplitMoveResult.AlreadyThere => Loc.Of("Already in this mode."),
                SplitMoveResult.Full => Loc.Of("This profile is full."),
                _ => "",
            };
            if (CustomRuleError.Length == 0)
            {
                CustomRuleValue = "";
            }

            ReloadActiveProfile();
            ApplyAppFilter();
            return;
        }

        var kind = SplitTargetKind.Normalize(CustomRuleKind);
        if (kind == SplitTargetKind.App) kind = SplitTargetKind.Process;

        var normalizedValue = SplitTunnelProfileStore.NormalizeValue(kind, raw);
        if (normalizedValue.Length == 0)
        {
            CustomRuleError = CustomRuleKind switch
            {
                SplitTargetKind.Regex => Loc.Of("That regular expression is not valid."),
                SplitTargetKind.Ip => Loc.Of("Enter an address like 10.0.0.0/8."),
                SplitTargetKind.Domain => Loc.Of("Enter a domain like example.com."),
                SplitTargetKind.ProcessPath => Loc.Of("Enter a full image path."),
                _ => Loc.Of("That value is not valid."),
            };
            return;
        }

        var result = SplitTunnelProfileStore.SetApplication(profile, kind, normalizedValue, ActiveMode);
        Persist();
        CustomRuleError = result switch
        {
            SplitMoveResult.AlreadyThere => Loc.Of("Already in this mode."),
            SplitMoveResult.Full => Loc.Of("This profile is full."),
            _ => "",
        };
        if (CustomRuleError.Length == 0)
        {
            CustomRuleValue = "";
            IsCustomRuleOpen = false;
        }

        ReloadActiveProfile();
        ApplyAppFilter();
    }

    public IReadOnlyList<SplitRuleKindOption> RuleKinds { get; } = new[]
    {
        new SplitRuleKindOption(SplitTargetKind.Domain, "Domain", "example.com"),
        new SplitRuleKindOption(SplitTargetKind.Ip, "IP", "10.0.0.0/8"),
        new SplitRuleKindOption(SplitTargetKind.Process, "Process", "chrome.exe"),
        new SplitRuleKindOption(SplitTargetKind.ProcessPath, "Path", "C:\\Program Files\\Google\\Chrome\\Application\\chrome.exe"),
        new SplitRuleKindOption(SplitTargetKind.Keyword, "Keyword", "chrom"),
        new SplitRuleKindOption(SplitTargetKind.Suffix, "Suffix", "rome"),
        new SplitRuleKindOption(SplitTargetKind.Regex, "Regex", "^chrome.*\\.exe$"),
    };

    [RelayCommand]
    private void SelectRuleKind(string? kind)
    {
        CustomRuleKind = SplitTargetKind.Normalize(kind);
        if (CustomRuleKind == SplitTargetKind.App) CustomRuleKind = SplitTargetKind.Process;
        CustomRuleError = "";
        OnPropertyChanged(nameof(CustomRuleKindLabel));
        OnPropertyChanged(nameof(CustomRuleHint));
        OnPropertyChanged(nameof(CustomRuleHelp));
        OnPropertyChanged(nameof(IsProcessKind));
    }

    public bool IsProcessKind => SplitTargetKind.IsProcessKind(CustomRuleKind);

    public string CustomRuleKindLabel => RuleKinds
        .FirstOrDefault(k => k.Kind == CustomRuleKind)?.Label ?? Loc.Of("Process");

    public string CustomRuleHint => !UseAdvancedRuleKind
        ? Loc.Of("Add website or IP (e.g. youtube.com, 10.0.0.0/8)")
        : CustomRuleKind switch
        {
            SplitTargetKind.ProcessPath => "C:\\Program Files\\App\\app.exe",
            SplitTargetKind.Process => "chrome.exe",
            SplitTargetKind.Ip => "10.0.0.0/8",
            SplitTargetKind.Keyword => "chrom",
            SplitTargetKind.Regex => "^chrome.*\\.exe$",
            SplitTargetKind.Suffix => "rome",
            SplitTargetKind.Domain => "example.com",
            _ => "app.exe",
        };

    public string CustomRuleHelp => CustomRuleKind switch
    {
        SplitTargetKind.ProcessPath => Loc.Of("Exact image path"),
        SplitTargetKind.Process => Loc.Of("Image file name"),
        SplitTargetKind.Ip => Loc.Of("Address or range"),
        SplitTargetKind.Keyword => Loc.Of("Anywhere in the name"),
        SplitTargetKind.Regex => Loc.Of("Regular expression"),
        SplitTargetKind.Suffix => Loc.Of("Ends with"),
        SplitTargetKind.Domain => Loc.Of("Domain and subdomains"),
        _ => "",
    };

    [RelayCommand]
    private void RemoveRule(SplitRuleRow? row)
    {
        var profile = ActiveProfile;
        if (profile is null || row is null) return;

        if (!SplitTunnelProfileStore.RemoveValue(profile, row.Kind, row.Value)) return;

        Persist();
        ReloadActiveProfile();
        ApplyAppFilter();
    }

    [RelayCommand]
    private void MoveRule(SplitRuleRow? row)
    {
        var profile = ActiveProfile;
        if (profile is null || row is null) return;

        var next = NextVisibleMode(row.Action);

        var result = SplitTunnelProfileStore.SetApplication(profile, row.Kind, row.Value, next, row.DisplayName);
        if (result != SplitMoveResult.AlreadyThere)
        {
            Persist();
            ReloadActiveProfile();
            ApplyAppFilter();
        }
    }

    [RelayCommand]
    private async Task ClearMode()
    {
        var profile = ActiveProfile;
        if (profile is null) return;

        var rows = ActiveMode switch
        {
            SplitRouteAction.Bypass => profile.Bypass,
            SplitRouteAction.Block => profile.Block,
            _ => profile.Tunnel,
        };
        if (rows.Count == 0) return;

        if (!await Ui.ConfirmAsync(
                Loc.Of("Clear rules"),
                string.Format(Loc.Of("Remove all {0} rules from this mode?"), rows.Count)))
        {
            return;
        }

        SplitTunnelProfileStore.Clear(profile, ActiveMode);
        Persist();
        ReloadActiveProfile();
        ApplyAppFilter();
    }

    [ObservableProperty] private bool _splitTunnelEnabled;
    partial void OnSplitTunnelEnabledChanged(bool value)
    {
        if (_suppressPersist) return;
        _settingsService.Settings.SplitTunnelEnabled = value;

        if (value && IsAdminElevated && !SystemWideEnabled)
        {
            _suppressTunSideEffects = true;
            try { SystemWideEnabled = true; }
            finally { _suppressTunSideEffects = false; }
            _settingsService.Settings.SystemWideTunneling = true;
        }

        _settingsService.Save();
        RefreshStatus();
    }

    public bool IsAdminElevated { get; } = AdminElevation.IsAdministrator();

    [ObservableProperty] private bool _systemWideEnabled;
    partial void OnSystemWideEnabledChanged(bool value)
    {
        if (_suppressTunSideEffects) return;

        if (value && !IsAdminElevated)
        {
            _ = AskForElevationAsync();
            return;
        }

        _settingsService.Settings.SystemWideTunneling = value;
        _settingsService.Save();
        RefreshStatus();
    }

    [RelayCommand]
    private void RestartAsAdmin()
    {
        _ = TryRestartAsAdmin();
    }

    private async Task AskForElevationAsync()
    {
        if (await Ui.ConfirmElevationAsync() && TryRestartAsAdmin())
        {
            return;
        }

        _suppressTunSideEffects = true;
        try { SystemWideEnabled = false; }
        finally { _suppressTunSideEffects = false; }

        RefreshStatus();
    }

    private bool TryRestartAsAdmin()
    {
        _settingsService.Settings.SystemWideTunneling = true;
        _settingsService.Save();

        if (AdminElevation.TryRestartElevated(allowUntrustedPath: true)) return true;

        _settingsService.Settings.SystemWideTunneling = false;
        _settingsService.Save();
        return false;
    }

    [RelayCommand]
    private void EnableSystemWide() => SystemWideEnabled = true;

    public bool IsSplitActive =>
        SplitTunnelEnabled
        && SelectedProfile is not null
        && (BypassRows.Count + TunnelRows.Count + BlockRows.Count) > 0
        && SystemWideEnabled
        && _tun.State == TunState.Running;

    public bool ShowSystemWideWarning => SplitTunnelEnabled && !IsAdminElevated;

    public bool ShowEnableSystemWideButton => SplitTunnelEnabled && IsAdminElevated && !SystemWideEnabled;

    public string StatusText
    {
        get
        {
            if (!IsAdminElevated)
                return Loc.Of("Administrator rights are required for system-wide split tunnelling.");

            if (!SplitTunnelEnabled)
                return Loc.Of("Split tunnelling is off.");

            if (SelectedProfile is null)
                return Loc.Of("Create a profile to start routing applications.");

            if (!SystemWideEnabled)
                return Loc.Of("Turn on system-wide tunnelling to apply these rules.");

            if ((BypassRows.Count + TunnelRows.Count + BlockRows.Count) == 0)
                return Loc.Of("No rules yet. Add an application to this profile.");

            return _tun.State switch
            {
                TunState.Starting => Loc.Of("Starting the adapter…"),
                TunState.Running => string.Format(Loc.Of("Active — profile “{0}”"), SelectedProfile.Name),
                TunState.Stopping => Loc.Of("Stopping the adapter…"),
                TunState.Error => _tun.LastError ?? Loc.Of("The adapter failed to start."),
                _ => _tunnel.State == ConnectionState.Connected
                    ? Loc.Of("Waiting for the adapter…")
                    : Loc.Of("Rules are saved — they apply once you connect."),
            };
        }
    }

    private static readonly object BrushActive = Ui.FrozenBrush("#22C55E");
    private static readonly object BrushPending = Ui.FrozenBrush("#F59E0B");
    private static readonly object BrushError = Ui.FrozenBrush("#EF4444");
    private static readonly object BrushIdle = Ui.FrozenBrush("#6B7280");

    public object StatusBrush
    {
        get
        {
            if (!IsAdminElevated) return BrushError;
            if (!SplitTunnelEnabled) return BrushIdle;
            if (_tun.State == TunState.Error) return BrushError;
            if (IsSplitActive) return BrushActive;
            return BrushPending;
        }
    }

    private void RefreshStatus()
    {
        OnPropertyChanged(nameof(IsSplitActive));
        OnPropertyChanged(nameof(ShowSystemWideWarning));
        OnPropertyChanged(nameof(ShowEnableSystemWideButton));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(StatusBrush));
        OnPropertyChanged(nameof(HasProfiles));
        OnPropertyChanged(nameof(HasNoProfiles));
        OnPropertyChanged(nameof(DefaultOutbound));
        OnPropertyChanged(nameof(DefaultOutboundLabel));
        OnPropertyChanged(nameof(DefaultOutboundText));
        OnPropertyChanged(nameof(DefaultOutboundDescription));
    }

    private void OnTunStateChanged(object? sender, EventArgs e) => Post(RefreshStatus);

    private void OnTunnelStateChanged(object? sender, ConnectionState e) => Post(RefreshStatus);

    private void OnSettingsServiceChanged(object? sender, EventArgs e) => Post(() =>
    {
        var s = _settingsService.Settings;

        if (s.SystemWideTunneling != SystemWideEnabled)
        {
            _suppressTunSideEffects = true;
            try { SystemWideEnabled = s.SystemWideTunneling; }
            finally { _suppressTunSideEffects = false; }
        }

        if (s.SplitTunnelEnabled != SplitTunnelEnabled)
        {
            _suppressPersist = true;
            try { SplitTunnelEnabled = s.SplitTunnelEnabled; }
            finally { _suppressPersist = false; }
        }

        var activeId = s.ActiveSplitTunnelProfileId;
        if (!string.Equals(SelectedProfile?.Id, activeId, StringComparison.Ordinal))
        {
            LoadProfiles(activeId);
        }

        RefreshStatus();
    });

    private void Persist()
    {
        _settingsService.Save();
        RefreshStatus();
    }

    private SplitTunnelProfile? FindProfile(string id)
    {
        foreach (var p in _settingsService.Settings.SplitTunnelProfiles)
        {
            if (p is not null && string.Equals(p.Id, id, StringComparison.Ordinal)) return p;
        }
        return null;
    }

    private void LoadProfiles(string? selectId = null)
    {
        _loading = true;
        try
        {
            var settings = _settingsService.Settings;
            Profiles.Clear();

            foreach (var profile in settings.SplitTunnelProfiles)
            {
                if (profile is null) continue;
                Profiles.Add(new SplitProfileItem(
                    profile.Id,
                    profile.Name,
                    profile.DefaultOutbound,
                    profile.RuleCount));
            }

            var targetId = selectId
                ?? settings.ActiveSplitTunnelProfileId
                ?? "";
            var selected = Profiles.FirstOrDefault(p => string.Equals(p.Id, targetId, StringComparison.Ordinal))
                           ?? Profiles.FirstOrDefault();

            SelectedProfile = selected;
            _appliedProfileId = selected?.Id ?? "";
            if (selected is not null
                && !string.Equals(settings.ActiveSplitTunnelProfileId, selected.Id, StringComparison.Ordinal))
            {
                SplitTunnelProfileStore.SetActive(settings, selected.Id);
            }
        }
        finally
        {
            _loading = false;
        }

        ReloadActiveProfile();
        ApplyAppFilter();
        RefreshStatus();
    }

    private void ReloadActiveProfile()
    {
        var profile = ActiveProfile;

        BypassRows.Clear();
        BlockRows.Clear();
        TunnelRows.Clear();

        if (profile is not null)
        {
            foreach (var row in BuildRows(profile.Block, SplitRouteAction.Block)) BlockRows.Add(row);
            foreach (var row in BuildRows(profile.Tunnel, SplitRouteAction.Tunnel)) TunnelRows.Add(row);
            foreach (var row in BuildRows(profile.Bypass, SplitRouteAction.Bypass)) BypassRows.Add(row);

            if (SelectedProfile is not null)
            {
                SelectedProfile.DefaultOutbound = profile.DefaultOutbound;
                SelectedProfile.RuleCount = profile.RuleCount;
                SelectedProfile.Name = profile.Name;
            }
        }

        OnPropertyChanged(nameof(DefaultOutbound));
        OnPropertyChanged(nameof(DefaultOutboundLabel));
        OnPropertyChanged(nameof(DefaultOutboundText));
        OnPropertyChanged(nameof(DefaultOutboundDescription));
        OnPropertyChanged(nameof(ShowBypassTab));
        OnPropertyChanged(nameof(ShowTunnelTab));
        OnPropertyChanged(nameof(ShowBlockTab));
        EnsureActiveModeVisible();
        RefreshColumns();
    }

    private static IEnumerable<SplitRuleRow> BuildRows(
        IEnumerable<SplitTunnelRule> rules,
        string action)
    {
        foreach (var rule in rules)
        {
            if (rule is null) continue;
            var icon = InstalledAppsProvider.TryGetIconForRule(rule.Kind, rule.Value);
            yield return new SplitRuleRow(
                action,
                rule.Kind,
                rule.Value,
                string.IsNullOrWhiteSpace(rule.DisplayName)
                    ? DefaultLabel(rule.Kind, rule.Value)
                    : rule.DisplayName.Trim(),
                icon);
        }
    }

    private static string DefaultLabel(string kind, string value) => kind switch
    {
        SplitTargetKind.Process or SplitTargetKind.App => value,
        _ => value,
    };

    private static void Post(Action action) => Ui.Post(action);
}

public sealed partial class SplitProfileItem : ObservableObject
{
    public SplitProfileItem(string id, string name, string defaultOutbound, int ruleCount)
    {
        Id = id;
        _name = name;
        _defaultOutbound = defaultOutbound;
        _ruleCount = ruleCount;
    }

    public string Id { get; }

    [ObservableProperty] private string _name;
    [ObservableProperty] private string _defaultOutbound;
    [ObservableProperty] private int _ruleCount;

    public string OutboundIcon => DefaultOutbound switch
    {
        SplitOutbound.Direct => "Earth",
        SplitOutbound.Block => "BlockHelper",
        _ => "ShieldCheckOutline",
    };

    public string OutboundLabel => DefaultOutbound switch
    {
        SplitOutbound.Direct => Loc.Of("Direct"),
        SplitOutbound.Block => Loc.Of("Block"),
        _ => Loc.Of("Proxy"),
    };

    partial void OnDefaultOutboundChanged(string value)
    {
        OnPropertyChanged(nameof(OutboundIcon));
        OnPropertyChanged(nameof(OutboundLabel));
    }

    public string CountLabel => RuleCount.ToString();
}

public sealed partial class SplitAppOption : ObservableObject
{
    public SplitAppOption(string name, string exePath, string fileName, object? icon, bool isRunning)
    {
        Name = name;
        ExePath = exePath;
        FileName = fileName;
        Icon = icon;
        IsRunning = isRunning;
    }

    public string Name { get; }
    public string ExePath { get; }
    public string FileName { get; }
    public object? Icon { get; }
    public bool HasIcon => Icon is not null;
    public bool IsRunning { get; }

    public string SearchText => $"{Name}\n{FileName}\n{ExePath}";

    public int MatchRank(string needle)
    {
        if (string.IsNullOrEmpty(needle)) return 0;

        var withExe = needle.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? needle
            : needle + ".exe";

        if (string.Equals(FileName, withExe, StringComparison.OrdinalIgnoreCase)
            || string.Equals(FileName, needle, StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        if (FileName?.StartsWith(needle, StringComparison.OrdinalIgnoreCase) == true) return 1;
        if (Name?.StartsWith(needle, StringComparison.OrdinalIgnoreCase) == true) return 2;

        if (SearchText.IndexOf(needle, StringComparison.CurrentCultureIgnoreCase) >= 0) return 3;
        return -1;
    }

    [ObservableProperty] private string _mode = "";

    partial void OnModeChanged(string value)
    {
        OnPropertyChanged(nameof(Assigned));
        OnPropertyChanged(nameof(ModeLabel));
        OnPropertyChanged(nameof(ModeBrush));
    }

    public bool Assigned => Mode.Length > 0;

    public string ModeLabel => Mode switch
    {
        SplitRouteAction.Bypass => Loc.Of("Direct"),
        SplitRouteAction.Block => Loc.Of("Block"),
        SplitRouteAction.Tunnel => Loc.Of("VPN"),
        _ => Loc.Of("Add"),
    };

    public object ModeBrush => Mode switch
    {
        SplitRouteAction.Bypass => BypassBrush,
        SplitRouteAction.Block => BlockBrush,
        SplitRouteAction.Tunnel => TunnelBrush,
        _ => IdleBrush,
    };

    private static readonly object BypassBrush = Services.Ui.FrozenBrush("#F59E0B");
    private static readonly object BlockBrush = Services.Ui.FrozenBrush("#EF4444");
    private static readonly object TunnelBrush = Services.Ui.FrozenBrush("#00D4FF");
    private static readonly object IdleBrush = Services.Ui.FrozenBrush("#6B7280");
}

public sealed record SplitRuleRow(
    string Action,
    string Kind,
    string Value,
    string Label,
    object? AppIcon = null)
{
    public string Key => $"{Kind}\u0001{Value}";

    public string DisplayName => Label;

    public bool HasAppIcon => AppIcon is not null;

    public string ActionLabel => Action switch
    {
        SplitRouteAction.Bypass => Loc.Of("Direct"),
        SplitRouteAction.Block => Loc.Of("Block"),
        _ => Loc.Of("VPN"),
    };

    public string KindBadge => SplitTargetKind.Normalize(Kind) switch
    {
        SplitTargetKind.Domain => Loc.Of("Domain"),
        SplitTargetKind.Ip => "IP",
        SplitTargetKind.ProcessPath => Loc.Of("Path"),
        SplitTargetKind.Keyword => Loc.Of("Keyword"),
        SplitTargetKind.Regex => Loc.Of("Regex"),
        SplitTargetKind.Suffix => Loc.Of("Suffix"),
        _ => Loc.Of("App"),
    };

    public string Icon => SplitTargetKind.Normalize(Kind) switch
    {
        SplitTargetKind.Domain => "Web",
        SplitTargetKind.Ip => "IpNetwork",
        _ => "Application",
    };

    public object ActionBrush => Action switch
    {
        SplitRouteAction.Bypass => BypassBrush,
        SplitRouteAction.Block => BlockBrush,
        _ => TunnelBrush,
    };

    private static readonly object BypassBrush = Services.Ui.FrozenBrush("#F59E0B");
    private static readonly object BlockBrush = Services.Ui.FrozenBrush("#EF4444");
    private static readonly object TunnelBrush = Services.Ui.FrozenBrush("#00D4FF");
}

public sealed record SplitOutboundOption(string Key, string English, string Icon) : LocalizedItem
{
    public string Label => Loc.Of(English);
}

public sealed record SplitRuleKindOption(string Kind, string Label, string Example)
{
    public string LocalLabel => Loc.Of(Label);
}
