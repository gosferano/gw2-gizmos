using Gw2Gizmos.Data.Static.Events;

namespace Gw2Gizmos.Desktop.Core.Tests;

/// <summary>
/// The day-night cycle as the Events page and the Dashboard show it: what the chip and line say, a cycle row's bar
/// over the next two hours, and its settings and reminders persisting.
/// </summary>
public sealed class DayNightTests : IDisposable
{
    private readonly string _dataDirectory = Path.Combine(Path.GetTempPath(), $"gw2gizmos-tests-{Guid.NewGuid():N}");

    public DayNightTests()
    {
        Directory.CreateDirectory(_dataDirectory);
    }

    private static DateTimeOffset At(string time) => DateTimeOffset.Parse($"2026-12-04T{time}Z");

    [Theory]
    [InlineData("01:17:00", "Day · dusk in 23m")]
    [InlineData("01:39:30", "Day · dusk in 1m")]
    [InlineData("01:50:00", "Night · dawn in 35m")]
    [InlineData("00:30:00", "Day · dusk in 1h 10m")]
    public void It_says_the_stage_and_when_the_next_begins(string time, string text) =>
        Assert.Equal(text, DayNightViewModel.Describe(DayNightCycles.Tyria, At(time)));

    [Fact]
    public void A_row_covers_two_hours_from_a_little_before_now()
    {
        var subscriptions = new EventSubscriptionStore(new AppPaths(_dataDirectory));
        var row = new DayNightRowViewModel(DayNightCycles.Tyria, subscriptions);

        row.Refresh(At("01:30:20"));

        Assert.Equal(DayPhase.Day, row.Phase);
        Assert.Equal("Dusk in 9:40", row.Countdown);
        Assert.Equal(1, row.Segments.Sum(segment => segment.Width), precision: 9);
        Assert.Equal(
            [DayPhase.Day, DayPhase.Dusk, DayPhase.Night, DayPhase.Dawn, DayPhase.Day],
            row.Segments.Select(segment => segment.Phase));
        // The bar starts on the minute, 15 minutes back: now is just past an eighth of the way along.
        Assert.Equal((15 * 60 + 20) / 7200.0, row.Now, precision: 9);
    }

    [Fact]
    public void Reminders_before_night_and_day_are_kept_with_the_event_reminders()
    {
        var subscriptions = new EventSubscriptionStore(new AppPaths(_dataDirectory));
        var row = new DayNightRowViewModel(DayNightCycles.CanthaCastora, subscriptions);

        row.RemindBeforeNight = true;

        Assert.True(row.HasReminder);
        Assert.True(new EventSubscriptionStore(new AppPaths(_dataDirectory))
            .IsSubscribed(DayNightCycles.ReminderId(DayNightCycles.CanthaCastora, DayPhase.Night)));
    }

    [Fact]
    public void The_cycle_shows_and_its_rows_start_closed_until_changed()
    {
        var paths = new AppPaths(_dataDirectory);
        var store = new DayNightSettingsStore(paths);
        Assert.Equal((true, false), (store.Show, store.Expanded));

        store.Expanded = true;
        store.Show = false;

        var reloaded = new DayNightSettingsStore(paths);
        Assert.Equal((false, true), (reloaded.Show, reloaded.Expanded));
    }

    public void Dispose() => Directory.Delete(_dataDirectory, recursive: true);
}
