using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Sitka.Models;

namespace Sitka.Services;

/// <summary>
/// All bookmarks and annotations for one book, stored as a single JSON file.
/// </summary>
public sealed class BookAnnotations
{
    public List<Bookmark> Bookmarks { get; set; } = new();
    public List<Annotation> Annotations { get; set; } = new();
}

/// <summary>
/// Per-book bookmarks and annotations, stored as one JSON file per book
/// under <see cref="AppData.AnnotationsFolder"/>. The file name is a stable
/// hash of the book's absolute path (first 32 hex chars of its SHA-256),
/// so the file survives the book being renamed on disk only if its path
/// stays the same — moving the book starts a fresh annotation file, which
/// is the accepted trade-off for never having to scan file contents.
/// The file shape is <c>{ "bookmarks": [...], "annotations": [...] }</c>.
/// Never throws: missing or corrupt files load as empty, failed saves are
/// ignored.
/// </summary>
public static class AnnotationsService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    /// <summary>
    /// Loads the bookmarks and annotations for the book at
    /// <paramref name="bookPath"/>, or empty lists if none are stored yet
    /// or the file is unreadable/corrupt.
    /// </summary>
    public static BookAnnotations Load(string bookPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bookPath);

        try
        {
            string path = FilePathFor(bookPath);
            if (!File.Exists(path))
            {
                return new BookAnnotations();
            }

            string json = File.ReadAllText(path);
            return JsonSerializer.Deserialize<BookAnnotations>(json, JsonOptions)
                ?? new BookAnnotations();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            return new BookAnnotations();
        }
    }

    /// <summary>Saves the bookmarks and annotations for the book. Failures are ignored.</summary>
    public static void Save(string bookPath, BookAnnotations data)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bookPath);
        ArgumentNullException.ThrowIfNull(data);

        try
        {
            AppData.EnsureFolders();
            string json = JsonSerializer.Serialize(data, JsonOptions);
            File.WriteAllText(FilePathFor(bookPath), json);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            // Annotations stay in memory for this session.
        }
    }

    /// <summary>
    /// Adds a bookmark, replacing any existing bookmark with the same
    /// <see cref="Bookmark.Id"/> (upsert). Never throws.
    /// </summary>
    public static void AddBookmark(string bookPath, Bookmark b)
    {
        ArgumentNullException.ThrowIfNull(b);

        try
        {
            BookAnnotations data = Load(bookPath);
            data.Bookmarks.RemoveAll(x => x.Id == b.Id);
            data.Bookmarks.Add(b);
            Save(bookPath, data);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
        }
    }

    /// <summary>Removes the bookmark with the given id, if present. Never throws.</summary>
    public static void RemoveBookmark(string bookPath, string id)
    {
        try
        {
            BookAnnotations data = Load(bookPath);
            if (data.Bookmarks.RemoveAll(x => x.Id == id) > 0)
            {
                Save(bookPath, data);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
        }
    }

    /// <summary>
    /// Adds an annotation, replacing any existing annotation with the same
    /// <see cref="Annotation.Id"/> (upsert). Never throws.
    /// </summary>
    public static void AddAnnotation(string bookPath, Annotation a)
    {
        ArgumentNullException.ThrowIfNull(a);

        try
        {
            BookAnnotations data = Load(bookPath);
            data.Annotations.RemoveAll(x => x.Id == a.Id);
            data.Annotations.Add(a);
            Save(bookPath, data);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
        }
    }

    /// <summary>Removes the annotation with the given id, if present. Never throws.</summary>
    public static void RemoveAnnotation(string bookPath, string id)
    {
        try
        {
            BookAnnotations data = Load(bookPath);
            if (data.Annotations.RemoveAll(x => x.Id == id) > 0)
            {
                Save(bookPath, data);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
        }
    }

    /// <summary>
    /// File for a book: SHA-256 of its absolute path, first 32 hex chars,
    /// plus ".json". Hashing (rather than the file name) keeps the name
    /// filesystem-safe for any path and stable across runs.
    /// </summary>
    private static string FilePathFor(string bookPath)
    {
        string absolute = Path.GetFullPath(bookPath);
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(absolute));
        string name = Convert.ToHexString(hash).ToLowerInvariant()[..32] + ".json";
        return Path.Combine(AppData.AnnotationsFolder, name);
    }
}
