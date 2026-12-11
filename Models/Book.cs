namespace Sitka.Models;

/// <summary>
/// A single book in the reader, regardless of source format.
/// Produced by the format parsers (EPUB/MOBI/FB2/CBZ/PDF) and consumed by
/// the library, the reader view, and the annotation store.
/// </summary>
public sealed class Book
{
    public required string Title { get; set; }
    public List<string> Authors { get; set; } = new();
    public string? Publisher { get; set; }
    public string? Description { get; set; }
    public string? Language { get; set; }
    public string? Identifier { get; set; }

    /// <summary>One of "EPUB", "MOBI", "FB2", "CBZ", "PDF".</summary>
    public required string Format { get; set; }

    /// <summary>Absolute path of the original book file on disk.</summary>
    public required string SourcePath { get; set; }

    /// <summary>
    /// Folder the book was extracted/unpacked into (EPUB/CBZ/FB2/MOBI);
    /// null for PDF, which is read in place.
    /// </summary>
    public string? ContentFolder { get; set; }

    /// <summary>Cached cover image path under AppData covers, or null if none.</summary>
    public string? CoverPath { get; set; }

    /// <summary>Raw cover image bytes, when the parser extracted one.</summary>
    public byte[]? CoverImage { get; set; }

    public List<TocEntry> TableOfContents { get; set; } = new();
    public List<Chapter> Chapters { get; set; } = new();

    /// <summary>First chapter href (relative to <see cref="ContentFolder"/>).</summary>
    public string? StartHref { get; set; }

    /// <summary>EPUB only: OPF path relative to <see cref="ContentFolder"/>.</summary>
    public string? OpfPath { get; set; }

    /// <summary>PDF only: path to the PDF file.</summary>
    public string? PdfPath { get; set; }
}

/// <summary>One node of the book's table of contents, possibly nested.</summary>
public sealed class TocEntry
{
    public required string Title { get; set; }
    public string? Href { get; set; }
    public int Level { get; set; }
    public List<TocEntry> Children { get; set; } = new();
}

/// <summary>One readable unit of a book (a chapter / spine item / page range).</summary>
public sealed class Chapter
{
    public required string Id { get; set; }
    public required string Title { get; set; }

    /// <summary>Relative path of the chapter file within the content folder.</summary>
    public required string FileName { get; set; }
}
