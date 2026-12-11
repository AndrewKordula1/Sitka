using System.Drawing;

namespace Sitka.Services;

/// <summary>
/// The font families installed on this Windows machine, for the reader
/// toolbar's font picker (and the Settings dialog). Uses System.Drawing,
/// which enumerates via GDI+ — no Win2D / DirectWrite dependency.
/// </summary>
public static class SystemFonts
{
    // Fallback when enumeration fails (e.g. no GDI+): the families the
    // reader shipped with, so the picker still works.
    private static readonly string[] FallbackFamilies =
    {
        "Georgia", "Segoe UI", "Times New Roman", "Arial", "Verdana", "Consolas",
    };

    private static List<string>? _cached;

    public static IReadOnlyList<string> GetFamilies()
    {
        if (_cached != null)
            return _cached;
        try
        {
            var names = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var family in FontFamily.Families)
            {
                string name = family.Name;
                // "@..." are the vertical-writing variants of a family;
                // they are not useful as a reading font.
                if (!string.IsNullOrWhiteSpace(name) && !name.StartsWith("@", StringComparison.Ordinal))
                    names.Add(name);
            }
            _cached = names.Count > 0 ? names.ToList() : FallbackFamilies.ToList();
        }
        catch
        {
            _cached = FallbackFamilies.ToList();
        }
        return _cached;
    }
}
