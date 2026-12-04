namespace Gw2Gizmos.Data.Static.Events;

/// <summary>A stage of Tyria's day-night cycle.</summary>
public enum DayPhase
{
    Day,
    Dusk,
    Night,
    Dawn
}

/// <summary>One stage of a cycle and how long it lasts in real time.</summary>
public sealed record DayPhaseLength(DayPhase Phase, TimeSpan Length);

/// <summary>A stretch of one stage, in UTC.</summary>
public sealed record DayPhaseSpan(DayPhase Phase, DateTimeOffset StartUtc, DateTimeOffset EndUtc);

/// <summary>
/// A day-night cycle: its stages in order from day, and when in UTC a day starts. Every cycle lasts 2 hours of real
/// time, so it repeats 12 times a day at the same minutes past each even hour.
/// </summary>
public sealed record DayNightCycle
{
    /// <summary>Stable key (e.g. "tyria"), for reminders.</summary>
    public required string Id { get; init; }

    /// <summary>E.g. "Tyria".</summary>
    public required string Name { get; init; }

    /// <summary>The releases whose maps follow it, e.g. "Core, HoT, PoF, Janthir".</summary>
    public required string Releases { get; init; }

    /// <summary>When a day starts, past midnight UTC (and every 2 hours after).</summary>
    public required TimeSpan DayStartUtc { get; init; }

    /// <summary>The stages from day on, filling the 2 hours.</summary>
    public required IReadOnlyList<DayPhaseLength> Phases { get; init; }

    public TimeSpan Length => TimeSpan.FromTicks(Phases.Sum(phase => phase.Length.Ticks));

    /// <summary>The stage at <paramref name="nowUtc"/>, on a map running <paramref name="lag"/> late (Dry Top).
    /// </summary>
    public DayPhaseSpan At(DateTimeOffset nowUtc, TimeSpan lag = default)
    {
        long length = Length.Ticks;
        long sinceDay = ((nowUtc.UtcTicks - DayStartUtc.Ticks - lag.Ticks) % length + length) % length;
        DateTimeOffset start = nowUtc - TimeSpan.FromTicks(sinceDay);
        foreach (DayPhaseLength phase in Phases)
        {
            if (sinceDay < phase.Length.Ticks)
            {
                return new DayPhaseSpan(phase.Phase, start, start + phase.Length);
            }

            sinceDay -= phase.Length.Ticks;
            start += phase.Length;
        }

        throw new InvalidOperationException("A cycle's stages fill its length.");
    }

    /// <summary>The stages from the one at <paramref name="fromUtc"/> to the one at <paramref name="toUtc"/>.</summary>
    public IEnumerable<DayPhaseSpan> Between(DateTimeOffset fromUtc, DateTimeOffset toUtc, TimeSpan lag = default)
    {
        for (DayPhaseSpan span = At(fromUtc, lag); span.StartUtc < toUtc; span = At(span.EndUtc, lag))
        {
            yield return span;
        }
    }

    /// <summary>When each day of the cycle starts, past midnight UTC: what a "before day" reminder rings for.</summary>
    public IReadOnlyList<TimeSpan> StartsUtc(DayPhase phase)
    {
        TimeSpan offset = DayStartUtc;
        foreach (DayPhaseLength stage in Phases.TakeWhile(stage => stage.Phase != phase))
        {
            offset += stage.Length;
        }

        return Schedule.Every(Length, offset);
    }
}

/// <summary>What time of day it is on a map: a cycle (maybe running late), or a time it's frozen at.</summary>
public sealed record MapDayNight(DayNightCycle? Cycle, TimeSpan Lag = default, DayPhase? FixedPhase = null);

/// <summary>
/// Tyria's day-night cycles, from the GW2 wiki's Day and night page and its event timer data (2026-12). Most of the
/// world follows the Tyrian cycle; Cantha and Castora have their own, with day and night the same length. Both last 2
/// hours. A few maps run late or are frozen at one time of day, and instances, dungeons, fractals and PvP maps keep
/// their own time, so they have none here.
/// </summary>
public static class DayNightCycles
{
    public static readonly DayNightCycle Tyria = new()
    {
        Id = "tyria",
        Name = "Tyria",
        Releases = "Core, HoT, PoF, Janthir",
        DayStartUtc = TimeSpan.FromMinutes(30),
        Phases =
        [
            new(DayPhase.Day, TimeSpan.FromMinutes(70)),
            new(DayPhase.Dusk, TimeSpan.FromMinutes(5)),
            new(DayPhase.Night, TimeSpan.FromMinutes(40)),
            new(DayPhase.Dawn, TimeSpan.FromMinutes(5)),
        ],
    };

    public static readonly DayNightCycle CanthaCastora = new()
    {
        Id = "cantha",
        Name = "Cantha · Castora",
        Releases = "EoD, VoE",
        DayStartUtc = TimeSpan.FromMinutes(40),
        Phases =
        [
            new(DayPhase.Day, TimeSpan.FromMinutes(55)),
            new(DayPhase.Dusk, TimeSpan.FromMinutes(5)),
            new(DayPhase.Night, TimeSpan.FromMinutes(55)),
            new(DayPhase.Dawn, TimeSpan.FromMinutes(5)),
        ],
    };

    public static readonly IReadOnlyList<DayNightCycle> All = [Tyria, CanthaCastora];

    /// <summary>
    /// A reminder before each cycle's night and day, as events the reminder service rings for when subscribed. They
    /// aren't in the Events list (<see cref="EventSchedule"/>): the cycle rows offer them.
    /// </summary>
    public static readonly IReadOnlyList<ScheduledEvent> Reminders = All
        .SelectMany(cycle => new[] { Reminder(cycle, DayPhase.Night), Reminder(cycle, DayPhase.Day) })
        .ToList();

    // Dry Top runs 28 Tyrian minutes behind: 2 minutes 20 seconds of real time, at 12 Tyrian minutes a real one.
    private const int DryTop = 988;
    private const int BitterfrostFrontier = 1178;
    private const int ArmisticeBastion = 1315;

    // Always at one time of day: Draconis Mons, Mistlock Sanctuary, Thousand Seas Pavilion.
    private static readonly IReadOnlyDictionary<int, DayPhase> Frozen = new Dictionary<int, DayPhase>
    {
        [1195] = DayPhase.Day,
        [1206] = DayPhase.Day,
        [1465] = DayPhase.Day,
    };

    // The open world, cities and WvW follow the cycle (map types from /v2/maps).
    private static readonly HashSet<string> CycleTypes =
        ["Public", "Center", "BlueHome", "GreenHome", "RedHome", "JumpPuzzle", "EdgeOfTheMists"];

    /// <summary>The time of day on a map, by its /v2/maps id, type and region; null when it keeps its own.</summary>
    public static MapDayNight? ForMap(int mapId, string type, string? regionName)
    {
        if (Frozen.TryGetValue(mapId, out DayPhase phase))
        {
            return new MapDayNight(null, FixedPhase: phase);
        }

        // Bitterfrost Frontier holds at night until the Beacons of Koda meta is done, so its time isn't knowable.
        if (mapId == BitterfrostFrontier || (!CycleTypes.Contains(type) && mapId != ArmisticeBastion))
        {
            return null;
        }

        DayNightCycle cycle = regionName is "Cantha" or "Castora" ? CanthaCastora : Tyria;
        return new MapDayNight(cycle, mapId == DryTop ? TimeSpan.FromSeconds(140) : TimeSpan.Zero);
    }

    /// <summary>The id of a cycle's reminder before a stage, e.g. "daynight-tyria-night".</summary>
    public static string ReminderId(DayNightCycle cycle, DayPhase phase) =>
        $"daynight-{cycle.Id}-{phase.ToString().ToLowerInvariant()}";

    private static ScheduledEvent Reminder(DayNightCycle cycle, DayPhase phase) => new()
    {
        Id = ReminderId(cycle, phase),
        Name = phase.ToString(),
        Map = $"{cycle.Name.Replace(" · ", " and ")} maps",
        Kind = EventKind.MetaEvent,
        Expansion = cycle == Tyria ? Expansion.CoreTyria : Expansion.EndOfDragons,
        Duration = cycle.Phases.First(stage => stage.Phase == phase).Length,
        DailyTimesUtc = cycle.StartsUtc(phase),
    };
}
