using System.Text.Json;
using Sitka.Models;

namespace Sitka.Services;

/// <summary>
/// Loads and saves the library index (<see cref="LibraryEntry"/> list) as
/// JSON at <see cref="AppData.LibraryPath"/>. Entries are keyed by
/// <see cref="LibraryEntry.BookPath"/> (compared case-insensitively, as
/// Windows paths are). Never throws: a missing or corrupt file yields an
/// empty library on load, and failed saves are ignored.
/// </summary>
public static class LibraryService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
    };

    /// <summary>
    /// Loads the saved library, or an empty list if the file is missing,
    /// unreadable, or not valid library JSON. Stored cover paths that no
    /// longer exist are re-pointed at the current covers folder first
    /// (see <see cref="RebaseCoverPaths"/>).
    /// </summary>
    public static List<LibraryEntry> Load()
    {
        try
        {
            if (!File.Exists(AppData.LibraryPath))
            {
                return new List<LibraryEntry>();
            }

            string json = File.ReadAllText(AppData.LibraryPath);
            List<LibraryEntry> entries = JsonSerializer.Deserialize<List<LibraryEntry>>(json, JsonOptions)
                ?? new List<LibraryEntry>();
            RebaseCoverPaths(entries);
            return entries;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            return new List<LibraryEntry>();
        }
    }

    /// <summary>
    /// Cover paths are stored absolute, under the app-data folder as it
    /// was when the cover was extracted. If that folder has since moved
    /// or been renamed, the stored path stops existing even though the
    /// image itself is still in the covers folder under the same file
    /// name — so any entry whose cover path does not exist is re-pointed
    /// at the same file name in the current covers folder, when present.
    /// The healed path is persisted on the next save.
    /// </summary>
    private static void RebaseCoverPaths(List<LibraryEntry> entries)
    {
        foreach (LibraryEntry entry in entries)
        {
            if (string.IsNullOrEmpty(entry.CoverPath) || File.Exists(entry.CoverPath))
            {
                continue;
            }

            string rebased = Path.Combine(AppData.CoversFolder, Path.GetFileName(entry.CoverPath));
            if (File.Exists(rebased))
            {
                entry.CoverPath = rebased;
            }
        }
    }

    /// <summary>Saves the library. Failures are ignored.</summary>
    public static void Save(List<LibraryEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);

        try
        {
            AppData.EnsureFolders();
            string json = JsonSerializer.Serialize(entries, JsonOptions);
            File.WriteAllText(AppData.LibraryPath, json);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            // The in-memory library still applies for this session.
        }
    }

    /// <summary>
    /// Creates a library entry for <paramref name="book"/> or refreshes the
    /// existing one (matched by <see cref="Book.SourcePath"/>). Metadata
    /// (title, authors, format, cover) is always taken from the book;
    /// <see cref="LibraryEntry.Progress"/>, <see cref="LibraryEntry.LastLocation"/>
    /// and <see cref="LibraryEntry.DateAdded"/> are preserved for an existing
    /// entry, and <see cref="LibraryEntry.LastOpened"/> is stamped with now.
    /// The updated library is saved. Returns the entry.
    /// </summary>
    public static LibraryEntry AddOrUpdate(Book book)
    {
        ArgumentNullException.ThrowIfNull(book);

        try
        {
            List<LibraryEntry> entries = Load();
            LibraryEntry? existing = Find(entries, book.SourcePath);
            DateTime now = DateTime.UtcNow;

            if (existing is null)
            {
                var entry = new LibraryEntry
                {
                    BookPath = book.SourcePath,
                    Title = book.Title,
                    Authors = new List<string>(book.Authors),
                    Format = book.Format,
                    CoverPath = book.CoverPath,
                    Progress = 0,
                    LastLocation = null,
                    LastOpened = now,
                    DateAdded = now,
                };
                entries.Add(entry);
                Save(entries);
                return entry;
            }

            existing.Title = book.Title;
            existing.Authors = new List<string>(book.Authors);
            existing.Format = book.Format;
            existing.CoverPath = book.CoverPath;
            existing.LastOpened = now;
            // Progress, LastLocation and DateAdded are deliberately kept.
            Save(entries);
            return existing;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            // Never throw: return a transient entry built from the book so
            // the caller can still open it this session.
            return new LibraryEntry
            {
                BookPath = book.SourcePath,
                Title = book.Title,
                Authors = new List<string>(book.Authors),
                Format = book.Format,
                CoverPath = book.CoverPath,
                DateAdded = DateTime.UtcNow,
                LastOpened = DateTime.UtcNow,
            };
        }
    }

    /// <summary>
    /// Records reading progress for the book at <paramref name="bookPath"/>.
    /// <paramref name="progress"/> is clamped to 0.0–1.0 and
    /// <see cref="LibraryEntry.LastOpened"/> is stamped with now. Does
    /// nothing if the book has no library entry yet (call
    /// <see cref="AddOrUpdate"/> when a book is first opened). Never throws.
    /// </summary>
    public static void UpdateProgress(string bookPath, double progress, string? lastLocation)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bookPath);

        try
        {
            List<LibraryEntry> entries = Load();
            LibraryEntry? entry = Find(entries, bookPath);
            if (entry is null)
            {
                return;
            }

            entry.Progress = Math.Clamp(progress, 0, 1);
            entry.LastLocation = lastLocation;
            entry.LastOpened = DateTime.UtcNow;
            Save(entries);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            // Progress is best effort; the session keeps going.
        }
    }

    private static LibraryEntry? Find(List<LibraryEntry> entries, string bookPath) =>
        entries.FirstOrDefault(e =>
            string.Equals(e.BookPath, bookPath, StringComparison.OrdinalIgnoreCase));
}
