using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Gw2Gizmos.Data.Static.Events;
using Gw2Gizmos.Desktop.Core.Mvvm;
using Gw2Gizmos.Desktop.Core.Ui;

namespace Gw2Gizmos.Desktop.Core;

/// <summary>
/// Tyria's day-night cycle for the Events page (a chip in its toolbar that opens a row per cycle) and the Dashboard
/// (a line under the map being played). The chip and the line follow the map the game is on: its cycle, or the time
/// it's frozen at; the chip shows Tyria's when the game isn't running or the map keeps its own time. A one-second timer
/// keeps them current. Singleton, shared by both pages.
/// </summary>
public sealed class DayNightViewModel : ViewModelBase
{
    private readonly DayNightSettingsStore _settings;
    private readonly LiveGameMonitor _liveGame;
    private readonly MapNames _mapNames;
    private readonly IUiTimer _timer;
    private int _mapId;
    private bool _mapLookupPending;
    private MapDayNight? _map;
    private string _chipText = string.Empty;
    private string _chipTip = string.Empty;
    private bool _chipIsNight;
    private string? _mapLine;
    private bool _mapLineIsNight;

    public DayNightViewModel(
        DayNightSettingsStore settings,
        EventSubscriptionStore subscriptions,
        LiveGameMonitor liveGame,
        MapNames mapNames,
        IUiDispatcher dispatcher)
    {
        _settings = settings;
        _liveGame = liveGame;
        _mapNames = mapNames;
        Rows = DayNightCycles.All.Select(cycle => new DayNightRowViewModel(cycle, subscriptions)).ToList();
        _settings.Changed += () => dispatcher.Post(() =>
        {
            OnPropertyChanged(nameof(IsShown));
            OnPropertyChanged(nameof(IsExpanded));
            OnPropertyChanged(nameof(HasMapLine));
        });

        Refresh();
        _timer = dispatcher.CreateTimer(TimeSpan.FromSeconds(1), Refresh);
        _timer.Start();
    }

    /// <summary>A row per cycle, for the Events page.</summary>
    public IReadOnlyList<DayNightRowViewModel> Rows { get; }

    /// <summary>The cycle shows at all (Settings); on by default.</summary>
    public bool IsShown => _settings.Show;

    /// <summary>The Events page has its cycle rows open; remembered.</summary>
    public bool IsExpanded
    {
        get => _settings.Expanded;
        set
        {
            if (_settings.Expanded != value)
            {
                _settings.Expanded = value;
                OnPropertyChanged();
            }
        }
    }

    /// <summary>E.g. "Day · dusk in 23m" or "Always day".</summary>
    public string ChipText
    {
        get => _chipText;
        private set => SetProperty(ref _chipText, value);
    }

    /// <summary>Whose time the chip shows, e.g. "Tyria" or "Cantha · Castora (this map)".</summary>
    public string ChipTip
    {
        get => _chipTip;
        private set => SetProperty(ref _chipTip, value);
    }

    /// <summary>Night or dawn on the chip: a moon, not a sun.</summary>
    public bool ChipIsNight
    {
        get => _chipIsNight;
        private set => SetProperty(ref _chipIsNight, value);
    }

    /// <summary>The time of day on the map being played, for the Dashboard; null when it keeps its own time.</summary>
    public string? MapLine
    {
        get => _mapLine;
        private set
        {
            if (SetProperty(ref _mapLine, value))
            {
                OnPropertyChanged(nameof(HasMapLine));
            }
        }
    }

    public bool HasMapLine => IsShown && MapLine is not null;

    /// <summary>Night or dawn on the map being played.</summary>
    public bool MapLineIsNight
    {
        get => _mapLineIsNight;
        private set => SetProperty(ref _mapLineIsNight, value);
    }

    /// <summary>"23m", "1h 05m", or (<paramref name="ticking"/>) "23:10" under an hour.</summary>
    public static string FormatUntil(TimeSpan span, bool ticking = false)
    {
        if (span < TimeSpan.Zero)
        {
            span = TimeSpan.Zero;
        }

        if (span.TotalHours >= 1)
        {
            return $"{(int)span.TotalHours}h {span.Minutes:00}m";
        }

        return ticking ? $"{span.Minutes}:{span.Seconds:00}" : $"{Math.Max(1, (int)Math.Ceiling(span.TotalMinutes))}m";
    }

    /// <summary>E.g. "Day · dusk in 23m", for a cycle (maybe running late) at a moment.</summary>
    public static string Describe(DayNightCycle cycle, DateTimeOffset now, TimeSpan lag = default)
    {
        DayPhaseSpan stage = cycle.At(now, lag);
        string next = cycle.At(stage.EndUtc, lag).Phase.ToString().ToLowerInvariant();
        return $"{stage.Phase} · {next} in {FormatUntil(stage.EndUtc - now)}";
    }

    private void Refresh()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        foreach (DayNightRowViewModel row in Rows)
        {
            row.Refresh(now);
        }

        LiveGameState game = _liveGame.Read();
        int mapId = game.IsRunning ? game.MapId : 0;
        if (mapId != _mapId)
        {
            _mapId = mapId;
            _map = null;
        }

        // Look the map up on a change, and keep retrying while it's missing (the worker's first maps sync may not
        // have landed yet).
        if (_mapId > 0 && _map is null && !_mapLookupPending)
        {
            _ = LoadMapAsync(_mapId);
        }

        MapDayNight? map = _mapId > 0 ? _map : null;
        foreach (DayNightRowViewModel row in Rows)
        {
            row.IsCurrentMap = map?.Cycle == row.Cycle;
        }

        if (map is { FixedPhase: { } fixedPhase })
        {
            MapLine = $"Always {fixedPhase.ToString().ToLowerInvariant()}";
            MapLineIsNight = fixedPhase is DayPhase.Night or DayPhase.Dawn;
        }
        else if (map is { Cycle: { } cycle })
        {
            MapLine = Describe(cycle, now, map.Lag);
            MapLineIsNight = cycle.At(now, map.Lag).Phase is DayPhase.Night or DayPhase.Dawn;
        }
        else
        {
            MapLine = null;
        }

        // The chip: the map being played when it has a time of day, otherwise Tyria's.
        if (MapLine is not null)
        {
            ChipText = MapLine;
            ChipIsNight = MapLineIsNight;
            ChipTip = $"{map!.Cycle?.Name ?? "This map"} (the map you're on)";
        }
        else
        {
            ChipText = Describe(DayNightCycles.Tyria, now);
            ChipIsNight = Rows[0].IsNight;
            ChipTip = DayNightCycles.Tyria.Name;
        }
    }

    private async Task LoadMapAsync(int mapId)
    {
        _mapLookupPending = true;
        try
        {
            MapPlace? place = await _mapNames.GetPlaceAsync(mapId);
            if (mapId == _mapId && place is not null)
            {
                // A map with no time of day reads as one checked, so it isn't looked up again each tick.
                _map = DayNightCycles.ForMap(mapId, place.Type, place.RegionName) ?? new MapDayNight(null);
            }
        }
        finally
        {
            _mapLookupPending = false;
        }
    }
}
