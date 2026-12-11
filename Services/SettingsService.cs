using System.Text.Json;
using Sitka.Models;

namespace Sitka.Services;

/// <summary>
/// Loads and saves <see cref="ReaderSettings"/> as JSON at
/// <see cref="AppData.SettingsPath"/>. Never throws: a missing or corrupt
/// file yields default settings on load, and a failed save is ignored
/// (the in-memory settings still apply for the running session).
/// </summary>
public static class SettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
    };

    /// <summary>
    /// Loads the saved settings, or the defaults if the file is missing,
    /// unreadable, or not valid settings JSON.
    /// </summary>
    public static ReaderSettings Load()
    {
        try
        {
            if (!File.Exists(AppData.SettingsPath))
            {
                return new ReaderSettings();
            }

            string json = File.ReadAllText(AppData.SettingsPath);
            var settings = JsonSerializer.Deserialize<ReaderSettings>(json, JsonOptions)
                ?? new ReaderSettings();

            // Settings files written before the Layout option existed only
            // have ReadingMode; carry a saved "Scrolled" over so the
            // choice is not lost. (The dialog keeps the two in sync, so a
            // file that has Layout set never has a stale ReadingMode.)
            if (string.Equals(settings.ReadingMode, "Scrolled", StringComparison.OrdinalIgnoreCase)
                && string.Equals(settings.Layout, "Single", StringComparison.OrdinalIgnoreCase))
            {
                settings.Layout = "Scrolled";
            }
            if (!string.Equals(settings.Layout, "Single", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(settings.Layout, "Two", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(settings.Layout, "Scrolled", StringComparison.OrdinalIgnoreCase))
            {
                settings.Layout = "Single";
            }
            return settings;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            return new ReaderSettings();
        }
    }

    /// <summary>Saves the settings. Failures are ignored.</summary>
    public static void Save(ReaderSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        try
        {
            AppData.EnsureFolders();
            string json = JsonSerializer.Serialize(settings, JsonOptions);
            File.WriteAllText(AppData.SettingsPath, json);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            // Settings stay in memory for this session; the next launch
            // simply falls back to the last good (or default) file.
        }
    }
}
