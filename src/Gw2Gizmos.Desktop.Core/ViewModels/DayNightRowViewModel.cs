using System;
using System.Collections.Generic;
using System.Linq;
using Gw2Gizmos.Data.Static.Events;
using Gw2Gizmos.Desktop.Core.Mvvm;

namespace Gw2Gizmos.Desktop.Core;

/// <summary>A stretch of one stage on a cycle row's time bar, as fractions of the bar.</summary>
/// <param name="Tip">E.g. "Night · 16:45–17:25", in local time.</param>
public sealed record DayNightSegment(double Start, double Width, DayPhase Phase, string Tip);

/// <summary>
/// One day-night cycle on the Events page: its stage now, when the next begins, its stages over the next two hours on
/// a time bar, and reminders before night and day. Refreshed each tick by <see cref="DayNightViewModel"/>.
/// </summary>
public sealed class DayNightRowViewModel : ViewModelBase
{
    /// <summary>How long the time bar covers, starting a little before now.</summary>
    public static readonly TimeSpan BarLength = TimeSpan.FromHours(2);

    private static readonly TimeSpan BarLead = TimeSpan.FromMinutes(15);

    private readonly EventSubscriptionStore _subscriptions;
    private DayPhase _phase;
    private string _countdown = string.Empty;
    private IReadOnlyList<DayNightSegment> _segments = [];
    private double _now;
    private bool _isCurrentMap;
    private DateTimeOffset _barStart;

    public DayNightRowViewModel(DayNightCycle cycle, EventSubscriptionStore subscriptions)
    {
        Cycle = cycle;
        _subscriptions = subscriptions;
    }

    public DayNightCycle Cycle { get; }

    public string Name => Cycle.Name;

    public string Releases => Cycle.Releases;

    /// <summary>The stage now.</summary>
    public DayPhase Phase
    {
        get => _phase;
        private set
        {
            if (SetProperty(ref _phase, value))
            {
                OnPropertyChanged(nameof(IsNight));
            }
        }
    }

    /// <summary>Night or dawn: the row shows a moon, not a sun.</summary>
    public bool IsNight => Phase is DayPhase.Night or DayPhase.Dawn;

    /// <summary>E.g. "Dusk in 23:10" or "Night in 1h 05m".</summary>
    public string Countdown
    {
        get => _countdown;
        private set => SetProperty(ref _countdown, value);
    }

    /// <summary>The stages over the bar's two hours.</summary>
    public IReadOnlyList<DayNightSegment> Segments
    {
        get => _segments;
        private set => SetProperty(ref _segments, value);
    }

    /// <summary>Where now is on the bar, as a fraction of it.</summary>
    public double Now
    {
        get => _now;
        private set => SetProperty(ref _now, value);
    }

    /// <summary>The map the game is on follows this cycle.</summary>
    public bool IsCurrentMap
    {
        get => _isCurrentMap;
        set => SetProperty(ref _isCurrentMap, value);
    }

    /// <summary>Remind before night starts; persisted with the event reminders.</summary>
    public bool RemindBeforeNight
    {
        get => _subscriptions.IsSubscribed(DayNightCycles.ReminderId(Cycle, DayPhase.Night));
        set => Subscribe(DayPhase.Night, value, nameof(RemindBeforeNight));
    }

    /// <summary>Remind before day starts; persisted with the event reminders.</summary>
    public bool RemindBeforeDay
    {
        get => _subscriptions.IsSubscribed(DayNightCycles.ReminderId(Cycle, DayPhase.Day));
        set => Subscribe(DayPhase.Day, value, nameof(RemindBeforeDay));
    }

    /// <summary>Either reminder is on: the bell reads as set.</summary>
    public bool HasReminder => RemindBeforeNight || RemindBeforeDay;

    public void Refresh(DateTimeOffset now)
    {
        DayPhaseSpan stage = Cycle.At(now);
        Phase = stage.Phase;
        string until = DayNightViewModel.FormatUntil(stage.EndUtc - now, ticking: true);
        Countdown = $"{Cycle.At(stage.EndUtc).Phase} in {until}";

        // The bar moves a minute at a time; within the minute only the marker does.
        DateTimeOffset barStart = new DateTimeOffset(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0, now.Offset)
            - BarLead;
        if (barStart != _barStart)
        {
            _barStart = barStart;
            Segments = Cycle.Between(barStart, barStart + BarLength)
                .Select(span => Segment(span, barStart))
                .ToList();
        }

        Now = (now - barStart) / BarLength;
    }

    private static DayNightSegment Segment(DayPhaseSpan span, DateTimeOffset barStart)
    {
        DateTimeOffset start = span.StartUtc < barStart ? barStart : span.StartUtc;
        DateTimeOffset end = span.EndUtc > barStart + BarLength ? barStart + BarLength : span.EndUtc;
        string tip = $"{span.Phase} · {span.StartUtc.ToLocalTime():HH:mm}–{span.EndUtc.ToLocalTime():HH:mm}";
        return new DayNightSegment((start - barStart) / BarLength, (end - start) / BarLength, span.Phase, tip);
    }

    private void Subscribe(DayPhase phase, bool value, string property)
    {
        string id = DayNightCycles.ReminderId(Cycle, phase);
        if (_subscriptions.IsSubscribed(id) != value)
        {
            _subscriptions.SetSubscribed(id, value);
            OnPropertyChanged(property);
            OnPropertyChanged(nameof(HasReminder));
        }
    }
}
