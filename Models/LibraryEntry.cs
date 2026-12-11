namespace Sitka.Models;

/// <summary>
/// One row of the persisted library (books.json): the book's identity and
/// metadata plus the reader's progress in it. The full <see cref="Book"/>
/// is re-parsed from disk on open; this entry is what survives between runs.
/// </summary>
public sealed class LibraryEntry
{
    /// <summary>Absolute path of the book file; the entry's identity.</summary>
    public required string BookPath { get; set; }

    public string Title { get; set; } = "";
    public List<string> Authors { get; set; } = new();
    public string Format { get; set; } = "";
    public string? CoverPath { get; set; }

    /// <summary>Reading progress, 0.0 (unstarted) to 1.0 (finished).</summary>
    public double Progress { get; set; }

    /// <summary>Last reading position: CFI (EPUB) or chapter index / page.</summary>
    public string? LastLocation { get; set; }

    public DateTime LastOpened { get; set; }
    public DateTime DateAdded { get; set; }
}
