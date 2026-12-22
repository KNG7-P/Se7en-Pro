using System;
using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Se7enPro.Services;

namespace Se7enPro.ViewModels;

public enum LogEngineFilter
{
    All,
    Errors,
    Psiphon,
    V2Ray,
    WARP,
    Tor,
    Tunnel,
    SHARD,
    Foxy,
    Lantern,
    Veep,
    Proton,
    VpnGate,
    Chain,
    System,
}

public sealed record LogEngineFilterItem(LogEngineFilter Filter, string English, string Icon, string Channel)
    : LocalizedItem
{
    public string Label => Loc.Of(English);
}

public enum LogSeverity
{
    Plain,
    Info,
    Success,
    Warning,
    Error,
}

public sealed record LogLine(string Time, string Channel, LogSeverity Severity, string Message)
{
    public string ChannelLabel => Channel.ToUpperInvariant();

    public string Raw => string.IsNullOrEmpty(Time)
        ? $"[{Channel}] {Message}"
        : $"{Time} [{Channel}] {Message}";
}

public sealed partial class LogsViewModel : PageViewModelBase
{
    private readonly ITunnelCoreManager _tunnel;
    private readonly ISettingsService _settings;
    private readonly INavigationService _navigation;
    private readonly ITunManager _tun;
    private const int MaxDisplayedLines = 1000;
    private const int PruneChunk = 150;

    private readonly ConcurrentQueue<string> _pending = new();
    internal bool IsDraggingScrollBar { get; set; }
    private readonly UiTimer _flushTimer;
    private readonly List<LogLine> _allLines = new();
    private readonly EventHandler<PageViewModelBase?> _navigatedHandler;
    private bool _isViewActive;
    private bool _needsRefreshOnActivate;
    private int _flushTimerRunning;

    public override string Title => "Logs";
    public override string Route => "logs";
    public override string Icon => "TextBoxOutline";

    public ObservableCollection<LogEngineFilterItem> EngineFilterOptions { get; } = new();

    private readonly LogEngineFilterItem[] _filters =
    {
        new(LogEngineFilter.All, "All Logs", "FormatListBulleted", ""),
        new(LogEngineFilter.Errors, "Errors & Warnings", "AlertOutline", ""),
        new(LogEngineFilter.Psiphon, "Psiphon Core", "ShieldOutline", LogTags.Psiphon),
        new(LogEngineFilter.WARP, "Cloudflare WARP", "LightningBoltOutline", LogTags.Aether),
        new(LogEngineFilter.Tor, "Tor Network", "Incognito", LogTags.Tor),
        new(LogEngineFilter.SHARD, "SHARD", "Grain", LogTags.Shard),
        new(LogEngineFilter.Foxy, "Foxy", "Firefox", LogTags.Foxy),
        new(LogEngineFilter.Lantern, "Lantern", "RadioTower", LogTags.Lantern),
        new(LogEngineFilter.Veep, "Veep", "ShieldCheck", LogTags.Veep),
        new(LogEngineFilter.V2Ray, "V2Ray / Xray", "HubOutline", LogTags.V2Ray),
        new(LogEngineFilter.Proton, "Proton", "ShieldOutline", LogTags.Proton),
        new(LogEngineFilter.VpnGate, "VPN Gate", "Earth", LogTags.VpnGate),
        new(LogEngineFilter.Chain, "Chained", "LinkVariant", LogTags.Chain),
        new(LogEngineFilter.Tunnel, "TUN & Routing", "Routes", LogTags.Tun),
        new(LogEngineFilter.System, "App & Lifecycle", "ApplicationBracketsOutline", LogTags.App),
    };

    private LogEngineFilterItem _selectedEngineFilterItem;
    public LogEngineFilterItem SelectedEngineFilterItem
    {
        get => _selectedEngineFilterItem;
        set
        {
            if (value is null || !SetProperty(ref _selectedEngineFilterItem, value)) return;
            OnPropertyChanged(nameof(IsEngineFiltered));
            ReapplyFilter();
        }
    }

    [ObservableProperty]
    private bool _autoScroll = true;

    [ObservableProperty]
    private string _filter = "";

    public BulkObservableCollection<LogLine> FilteredLines { get; } = new();

    public bool IsDarkTheme { get; private set; }
    private bool ReadTheme() => _settings.Settings.Theme switch
    {
        "light" => false,
        "system" => Ui.IsSystemDarkTheme(),
        _ => true,
    };

    public bool HasFilteredLines => FilteredLines.Count > 0;

    public string SearchPlaceholder =>
        string.Format(Loc.Of("Search notices and network logs… ({0} items)"), FilteredLines.Count);

    public bool IsEngineFiltered => SelectedEngineFilterItem.Filter != LogEngineFilter.All;

    private UiTimer? _filterDebounce;
    private int _flushTimerStartQueued;

    public LogsViewModel(ITunnelCoreManager tunnel, ISettingsService settings, INavigationService navigation, ITunManager tun)
    {
        _tunnel = tunnel;
        _settings = settings;
        IsDarkTheme = ReadTheme();
        _navigation = navigation;
        _tun = tun;
        _settings.SettingsChanged += OnSettingsChanged;

        _navigatedHandler = (_, page) =>
        {
            var wasActive = _isViewActive;
            _isViewActive = page is LogsViewModel || page?.Route == "logs";
            if (_isViewActive && (!wasActive || _needsRefreshOnActivate))
            {
                _needsRefreshOnActivate = false;
                ReapplyFilter();
            }
        };
        _navigation.Navigated += _navigatedHandler;
        _isViewActive = navigation.Current is LogsViewModel || navigation.Current?.Route == "logs";

        _selectedEngineFilterItem = _filters[0];
        EngineFilterOptions.Add(_selectedEngineFilterItem);

        if (tunnel.RecentLog is { } recent)
        {
            _allLines.AddRange(recent.TakeLast(MaxDisplayedLines).Select(Parse));
        }

        _flushTimer = new UiTimer(TimeSpan.FromMilliseconds(100), FlushPending);
        _tunnel.LogLineAppended += OnLogLineAppended;
        _tunnel.LogCleared += OnLogCleared;
        _tun.StateChanged += OnTunStateChanged;
        if (_tun.State != TunState.Off) OnTunStateChanged(_tun, EventArgs.Empty);

        ReapplyFilter();
    }

    partial void OnFilterChanged(string value)
    {
        DebounceFilter();
    }

    [RelayCommand]
    private void ToggleAutoScroll() => AutoScroll = !AutoScroll;

    [RelayCommand]
    private void Clear()
    {
        while (_pending.TryDequeue(out _)) { }
        _allLines.Clear();
        ReapplyFilter();
    }

    [RelayCommand]
    private void Copy()
    {
        if (FilteredLines.Count > 0)
        {
            Ui.SetClipboard(string.Join(Environment.NewLine, FilteredLines.Select(l => l.Raw)));
        }
    }

    private void DebounceFilter()
    {
        if (_filterDebounce is null)
        {
            _filterDebounce = new UiTimer(TimeSpan.FromMilliseconds(150), () =>
            {
                _filterDebounce!.Stop();
                ReapplyFilter();
            });
        }
        _filterDebounce.Stop();
        _filterDebounce.Start();
    }

    private void RefreshSources()
    {
        var channels = new HashSet<string>(StringComparer.Ordinal);
        bool errors = false;
        foreach (var line in _allLines)
        {
            channels.Add(line.Channel);
            errors |= line.Severity is LogSeverity.Error or LogSeverity.Warning;
        }
        int i = 1;
        foreach (var item in _filters.Skip(1))
        {
            if (item.Filter == LogEngineFilter.Errors ? errors : channels.Contains(item.Channel))
            {
                if (i >= EngineFilterOptions.Count || EngineFilterOptions[i] != item)
                    EngineFilterOptions.Insert(i, item);
                i++;
            }
            else if (i < EngineFilterOptions.Count && EngineFilterOptions[i] == item)
            {
                if (item == _selectedEngineFilterItem)
                {
                    _selectedEngineFilterItem = _filters[0];
                    OnPropertyChanged(nameof(SelectedEngineFilterItem));
                    OnPropertyChanged(nameof(IsEngineFiltered));
                }
                EngineFilterOptions.RemoveAt(i);
            }
        }
    }

    private void ReapplyFilter()
    {
        RefreshSources();
        var f = Filter?.Trim();
        var eng = SelectedEngineFilterItem;
        var hasText = !string.IsNullOrEmpty(f);

        var filtered = _allLines.Where(l =>
            Matches(eng, l) &&
            (!hasText || l.Message.Contains(f!, StringComparison.OrdinalIgnoreCase))
        ).ToList();

        FilteredLines.ResetWith(filtered);
        OnPropertyChanged(nameof(HasFilteredLines));
        OnPropertyChanged(nameof(SearchPlaceholder));
    }

    private void OnSettingsChanged(object? sender, EventArgs e)
    {
        Ui.Post(() =>
        {
            var dark = ReadTheme();
            if (dark == IsDarkTheme) return;
            IsDarkTheme = dark;
            OnPropertyChanged(nameof(IsDarkTheme));
        });
    }

    private void OnTunStateChanged(object? sender, EventArgs e)
    {
        var state = _tun.State;
        var detail = state == TunState.Error ? " " + LogSanitizer.Scrub(_tun.LastError ?? "") : "";
        var engine = WintunTunManager.NormalizeTunMethod(_settings.Settings.TunMethod) switch
        {
            "zeptun" => "Zeptun",
            "mihomo" => "Mihomo",
            _ => "tun2socks"
        };
        OnLogLineAppended(sender, $"[tun] {engine} {state}{detail}");
    }

    private void OnLogLineAppended(object? sender, string line)
    {
        _pending.Enqueue($"{DateTime.Now:HH:mm:ss} {line}");

        if (_pending.Count > MaxDisplayedLines + PruneChunk)
            for (int i = 0; i < PruneChunk && _pending.TryDequeue(out _); i++) { }

        if (Volatile.Read(ref _flushTimerRunning) != 0) return;
        if (Interlocked.CompareExchange(ref _flushTimerStartQueued, 1, 0) != 0) return;

        Ui.Post(() =>
        {
            Interlocked.Exchange(ref _flushTimerStartQueued, 0);
            if (Volatile.Read(ref _flushTimerRunning) == 0 && !_pending.IsEmpty)
            {
                Volatile.Write(ref _flushTimerRunning, 1);
                _flushTimer.Start();
            }
        });
    }

    private void OnLogCleared(object? sender, EventArgs e)
    {

        _pending.Clear();
        Ui.Post(() =>
        {
            _allLines.Clear();
            ReapplyFilter();
        });
    }

    private void FlushPending()
    {
        if (IsDraggingScrollBar) return;
        if (_pending.IsEmpty)
        {
            Volatile.Write(ref _flushTimerRunning, 0);
            _flushTimer.Stop();
            if (_pending.IsEmpty) return;
            Volatile.Write(ref _flushTimerRunning, 1);
            _flushTimer.Start();
        }

        var batch = new List<LogLine>(capacity: 128);
        const int maxPerTick = 250;
        while (batch.Count < maxPerTick && _pending.TryDequeue(out var line))
        {
            batch.Add(Parse(line));
        }

        if (batch.Count == 0) return;

        _allLines.AddRange(batch);
        bool pruned = _allLines.Count > MaxDisplayedLines + PruneChunk;
        if (pruned)
        {
            _allLines.RemoveRange(0, _allLines.Count - MaxDisplayedLines);
        }

        if (!_isViewActive)
        {
            _needsRefreshOnActivate = true;
            return;
        }

        if (pruned || batch.Count > 32)
        {
            ReapplyFilter();
            return;
        }
        RefreshSources();
        var f = Filter?.Trim();
        var matchingFromBatch = batch.Where(l => Matches(SelectedEngineFilterItem, l) &&
            (string.IsNullOrEmpty(f) || l.Message.Contains(f, StringComparison.OrdinalIgnoreCase))).ToList();
        if (matchingFromBatch.Count > 0)
        {
            FilteredLines.AddRange(matchingFromBatch);
            OnPropertyChanged(nameof(HasFilteredLines));
            OnPropertyChanged(nameof(SearchPlaceholder));
        }
    }

    private static bool Matches(LogEngineFilterItem item, LogLine line)
    {
        return item.Filter switch
        {
            LogEngineFilter.All => true,
            LogEngineFilter.Errors => line.Severity is LogSeverity.Error or LogSeverity.Warning,
            _ => line.Channel == item.Channel,
        };
    }

    private static readonly string[] ErrorWords =
        { "error", "fail", "fatal", "panic", "exception", "aborted", "denied", "refused", "unreachable" };
    private static readonly string[] WarningWords =
        { "warn", "blocked", "bypassed", "retry", "timeout", "timed out", "deadline exceeded", "expired", "fallback", "dropped" };
    private static readonly string[] SuccessWords =
        { "connected", "established", "listening", "ready", "success", "restored", "up again" };
    private static readonly string[] InfoWords =
        { "notice", "info", "route:", "saved route", "using upstream" };

    private static LogLine Parse(string raw)
    {
        var text = raw ?? "";
        var time = "";
        if (text.Length > 9 && char.IsDigit(text[0]) && char.IsDigit(text[1])
            && text[2] == ':' && text[5] == ':' && text[8] == ' ')
        {
            time = text[..8];
            text = text[9..];
        }

        var channel = LogTags.Of(text);
        var message = channel != null ? text[(text.IndexOf(']') + 1)..].TrimStart() : text;

        if (channel == LogTags.App && LogTags.Of(message) is { } inner)
        {
            channel = inner;
            message = message[(message.IndexOf(']') + 1)..].TrimStart();
        }
        return new LogLine(time, channel ?? LogTags.App, Classify(message), message);
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (!disposing) return;
        _settings.SettingsChanged -= OnSettingsChanged;
        _navigation.Navigated -= _navigatedHandler;
        _tunnel.LogLineAppended -= OnLogLineAppended;
        _tunnel.LogCleared -= OnLogCleared;
        _tun.StateChanged -= OnTunStateChanged;
        try { _flushTimer.Stop(); } catch { }
        Volatile.Write(ref _flushTimerRunning, 0);
        try { _filterDebounce?.Stop(); } catch { }
    }

    private static LogSeverity Classify(string message)
    {
        var lower = message.ToLowerInvariant();
        if (Contains(lower, ErrorWords)) return LogSeverity.Error;
        if (Contains(lower, WarningWords)) return LogSeverity.Warning;
        if (Contains(lower, SuccessWords)) return LogSeverity.Success;
        if (Contains(lower, InfoWords)) return LogSeverity.Info;
        return LogSeverity.Plain;
    }

    private static bool Contains(string haystack, string[] needles)
    {
        foreach (var n in needles)
        {
            if (haystack.Contains(n, StringComparison.Ordinal)) return true;
        }
        return false;
    }
}
