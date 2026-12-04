using System;
using System.IO;
using System.Text.Json;

namespace Gw2Gizmos.Desktop.Core;

/// <summary>
/// Whether the day-night cycle shows (the Events page's chip and rows, the Dashboard's line), and whether the Events
/// page has its rows open. Persisted in a per-user file, cached in memory and written through on change.
/// </summary>
public sealed class DayNightSettingsStore
{
    private readonly string _path;
    private readonly object _gate = new();
    private Settings _settings;

    public DayNightSettingsStore(AppPaths paths)
    {
        _path = paths.File("day-night-settings.json");
        _settings = Load();
    }

    /// <summary>Raised when a setting changes, so every view showing the cycle follows.</summary>
    public event Action? Changed;

    /// <summary>Show the cycle at all; on by default.</summary>
    public bool Show
    {
        get
        {
            lock (_gate)
            {
                return _settings.Show;
            }
        }
        set => Update(_settings with { Show = value });
    }

    /// <summary>The Events page has its cycle rows open; closed by default.</summary>
    public bool Expanded
    {
        get
        {
            lock (_gate)
            {
                return _settings.Expanded;
            }
        }
        set => Update(_settings with { Expanded = value });
    }

    private sealed record Settings(bool Show = true, bool Expanded = false);

    private void Update(Settings updated)
    {
        lock (_gate)
        {
            if (updated == _settings)
            {
                return;
            }

            _settings = updated;
            File.WriteAllText(_path, JsonSerializer.Serialize(updated));
        }

        Changed?.Invoke();
    }

    private Settings Load()
    {
        try
        {
            return File.Exists(_path)
                ? JsonSerializer.Deserialize<Settings>(File.ReadAllText(_path)) ?? new Settings()
                : new Settings();
        }
        catch (Exception)
        {
            return new Settings();
        }
    }
}
