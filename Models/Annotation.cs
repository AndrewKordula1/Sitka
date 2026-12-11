namespace Sitka.Models;

/// <summary>
/// A saved reading position the user can jump back to. <see cref="Location"/>
/// uses the same scheme as <see cref="LibraryEntry.LastLocation"/>:
/// an EPUB CFI, a chapter index, or a page number, depending on format.
/// </summary>
public sealed class Bookmark
{
    public required string Id { get; set; }
    public required string Location { get; set; }
    public string? Label { get; set; }
    public DateTime Created { get; set; }
}

/// <summary>
/// A highlight (with an optional note) anchored at a location in the book.
/// <see cref="Color"/> is a named highlight colour; "yellow" is the default.
/// </summary>
public sealed class Annotation
{
    public required string Id { get; set; }
    public required string Location { get; set; }
    public string? SelectedText { get; set; }
    public string Color { get; set; } = "yellow";
    public string? Note { get; set; }
    public DateTime Created { get; set; }
}
