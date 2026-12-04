using Gw2Gizmos.Data.Static.Events;

namespace Gw2Gizmos.Data.Static.Tests;

/// <summary>
/// Tyria's day-night cycles: the stage at any moment, from day starting 30 minutes past each even hour UTC (40 in
/// Cantha and Castora), and which maps follow which cycle.
/// </summary>
public sealed class DayNightCyclesTests
{
    private static DateTimeOffset At(string time) => DateTimeOffset.Parse($"2026-12-04T{time}Z");

    [Theory]
    [InlineData("00:24:59", DayPhase.Night)]
    [InlineData("00:25:00", DayPhase.Dawn)]
    [InlineData("00:30:00", DayPhase.Day)]
    [InlineData("01:39:59", DayPhase.Day)]
    [InlineData("01:40:00", DayPhase.Dusk)]
    [InlineData("01:45:00", DayPhase.Night)]
    [InlineData("02:25:00", DayPhase.Dawn)]
    [InlineData("23:59:59", DayPhase.Night)]
    public void Tyria_follows_its_seventy_minute_day(string time, DayPhase phase) =>
        Assert.Equal(phase, DayNightCycles.Tyria.At(At(time)).Phase);

    [Theory]
    [InlineData("00:34:59", DayPhase.Night)]
    [InlineData("00:35:00", DayPhase.Dawn)]
    [InlineData("00:40:00", DayPhase.Day)]
    [InlineData("01:35:00", DayPhase.Dusk)]
    [InlineData("01:40:00", DayPhase.Night)]
    [InlineData("02:34:59", DayPhase.Night)]
    public void Cantha_and_Castora_have_day_and_night_alike(string time, DayPhase phase) =>
        Assert.Equal(phase, DayNightCycles.CanthaCastora.At(At(time)).Phase);

    [Fact]
    public void A_stage_knows_when_it_started_and_ends()
    {
        DayPhaseSpan night = DayNightCycles.Tyria.At(At("02:00:00"));

        Assert.Equal((At("01:45:00"), At("02:25:00")), (night.StartUtc, night.EndUtc));
    }

    [Fact]
    public void The_stages_between_two_moments_run_end_to_end()
    {
        List<DayPhaseSpan> spans = DayNightCycles.Tyria.Between(At("01:00:00"), At("03:00:00")).ToList();

        Assert.Equal(
            [DayPhase.Day, DayPhase.Dusk, DayPhase.Night, DayPhase.Dawn, DayPhase.Day],
            spans.Select(span => span.Phase));
        Assert.All(spans.Zip(spans.Skip(1)), pair => Assert.Equal(pair.First.EndUtc, pair.Second.StartUtc));
    }

    [Fact]
    public void A_late_map_runs_its_stages_late()
    {
        // Dry Top is 2 minutes 20 seconds behind: still dusk when the rest of Tyria's night has begun.
        TimeSpan lag = DayNightCycles.ForMap(988, "Public", "Maguuma Wastes")!.Lag;

        Assert.Equal(DayPhase.Dusk, DayNightCycles.Tyria.At(At("01:46:00"), lag).Phase);
        Assert.Equal(DayPhase.Night, DayNightCycles.Tyria.At(At("01:47:20"), lag).Phase);
    }

    [Fact]
    public void Reminders_ring_for_each_night_and_day()
    {
        Assert.Equal(
            [TimeSpan.FromMinutes(105), TimeSpan.FromMinutes(225)],
            DayNightCycles.Tyria.StartsUtc(DayPhase.Night).Take(2));
        ScheduledEvent canthaDay = DayNightCycles.Reminders.Single(
            reminder => reminder.Id == DayNightCycles.ReminderId(DayNightCycles.CanthaCastora, DayPhase.Day));
        Assert.Equal(At("02:40:00"), canthaDay.NextStartUtc(At("01:00:00")));
    }

    [Theory]
    [InlineData(15, "Public", "Kryta", "tyria")] // Queensdale
    [InlineData(1442, "Public", "Cantha", "cantha")] // Seitung Province
    [InlineData(1595, "Public", "Castora", "cantha")] // Shipwreck Strand
    [InlineData(38, "Center", "World vs. World", "tyria")] // Eternal Battlegrounds
    [InlineData(1315, "Unknown", "World vs. World", "tyria")] // Armistice Bastion
    public void An_open_world_map_follows_its_region_cycle(int mapId, string type, string region, string cycle) =>
        Assert.Equal(cycle, DayNightCycles.ForMap(mapId, type, region)?.Cycle?.Id);

    [Theory]
    [InlineData(1195, "Public", "Ring of Fire")] // Draconis Mons
    [InlineData(1206, "Public", "Fractals of the Mists")] // Mistlock Sanctuary
    public void Some_maps_are_always_day(int mapId, string type, string region)
    {
        MapDayNight map = DayNightCycles.ForMap(mapId, type, region)!;

        Assert.Equal((null, DayPhase.Day), (map.Cycle, map.FixedPhase));
    }

    [Theory]
    [InlineData(1178, "Public", "Shiverpeak Mountains")] // Bitterfrost Frontier
    [InlineData(36, "Instance", "Ascalonian Catacombs")]
    [InlineData(549, "Pvp", "Player vs. Player")]
    public void A_map_keeping_its_own_time_has_none(int mapId, string type, string region) =>
        Assert.Null(DayNightCycles.ForMap(mapId, type, region));
}
