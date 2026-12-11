namespace Sitka.Models;

/// <summary>
/// Persisted reader preferences (settings.json). All values carry the
/// out-of-the-box defaults, so a fresh install reads sensibly.
/// </summary>
public sealed class ReaderSettings
{
    public string FontFamily { get; set; } = "Georgia";
    public double FontSize { get; set; } = 18;
    public double LineSpacing { get; set; } = 1.6;

    /// <summary>One of "Light", "Sepia", "Dark", "Invert", "Nord".</summary>
    public string Theme { get; set; } = "Light";

    /// <summary>One of "Paginated", "Scrolled". Kept for settings files
    /// written before the Layout option existed; Layout is authoritative.
    /// </summary>
    public string ReadingMode { get; set; } = "Paginated";

    /// <summary>
    /// One of "Single" (one page), "Two" (two-page spread) or "Scrolled"
    /// (one continuous column). Replaces ReadingMode as the layout choice.
    /// </summary>
    public string Layout { get; set; } = "Single";

    public bool Hyphenation { get; set; } = false;

    /// <summary>
    /// Folder the library watches/imports from. Empty means no folder chosen.
    /// </summary>
    public string LibraryFolder { get; set; } = "";

    /// <summary>Side margin in pixels around the reading column.</summary>
    public double Margin { get; set; } = 40;

    /// <summary>Text alignment: "justify", "left", "right" or "center".</summary>
    public string TextAlign { get; set; } = "justify";

    /// <summary>
    /// Id of the read-aloud voice (VoiceInformation.Id). Empty means the
    /// system default voice.
    /// </summary>
    public string TtsVoiceId { get; set; } = "";

    /// <summary>
    /// Colour the Highlight and Add note buttons use: one of "yellow",
    /// "green", "blue", "pink", "orange" — the names the reader page's
    /// highlight classes use. Chosen from the Highlight button's
    /// flyout; yellow is the default.
    /// </summary>
    public string HighlightColor { get; set; } = "yellow";
}
