namespace Sitka.Services;

/// <summary>
/// Central paths for the app's persisted state.
///
/// This is an UNPACKAGED app, so it has no package identity and the WinRT
/// <c>Windows.Storage.ApplicationData</c> APIs (LocalSettings / LocalFolder)
/// throw <c>InvalidOperationException</c> (0x80073D54) if called. All state
/// is therefore kept as plain files under
/// <c>%LOCALAPPDATA%\Sitka</c> — the same pattern proven by the
/// Weather app in this workspace. Nothing in this class touches WinRT.
/// </summary>
public static class AppData
{
    /// <summary>%LOCALAPPDATA%\Sitka — root for all persisted state.</summary>
    public static string Folder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Sitka");

    /// <summary>Reader preferences (see <see cref="SettingsService"/>).</summary>
    public static string SettingsPath => Path.Combine(Folder, "settings.json");

    /// <summary>The library index (see <see cref="LibraryService"/>).</summary>
    public static string LibraryPath => Path.Combine(Folder, "books.json");

    /// <summary>Cached cover images, one file per book.</summary>
    public static string CoversFolder => Path.Combine(Folder, "covers");

    /// <summary>Per-book bookmark/annotation files (see <see cref="AnnotationsService"/>).</summary>
    public static string AnnotationsFolder => Path.Combine(Folder, "annotations");

    /// <summary>Scratch space for downloads and extraction; safe to delete.</summary>
    public static string TempFolder => Path.Combine(Path.GetTempPath(), "Sitka");

    /// <summary>
    /// Creates the app folders if they do not exist yet. Safe to call on
    /// every startup. Best effort: a failure here must not stop the app
    /// from launching, so errors are swallowed — the individual services
    /// each tolerate a missing folder when they read or write.
    /// </summary>
    public static void EnsureFolders()
    {
        try
        {
            Directory.CreateDirectory(Folder);
            Directory.CreateDirectory(CoversFolder);
            Directory.CreateDirectory(AnnotationsFolder);
            Directory.CreateDirectory(TempFolder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The folders will be retried lazily by the service that needs
            // one; there is nothing useful to do at startup time.
        }
    }

}
