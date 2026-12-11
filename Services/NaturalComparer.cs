// NaturalComparer.cs — shared natural file-name ordering.
//
// Used by the comic parsers (CBZ, CBR) so image pages sort in reading
// order. Plain .NET only — no WinUI / Windows.UI types in this file.

namespace Sitka.Services;

/// <summary>
/// Compares file names naturally: runs of digits compare numerically, so
/// "page9.jpg" sorts before "page10.jpg" (plain string order would put
/// page10 first). Comparison is case-insensitive.
/// </summary>
internal sealed class NaturalComparer : IComparer<string>
{
    public int Compare(string? x, string? y)
    {
        if (ReferenceEquals(x, y))
        {
            return 0;
        }

        if (x is null)
        {
            return -1;
        }

        if (y is null)
        {
            return 1;
        }

        var i = 0;
        var j = 0;
        while (i < x.Length && j < y.Length)
        {
            var cx = x[i];
            var cy = y[j];
            if (char.IsDigit(cx) && char.IsDigit(cy))
            {
                var nx = ReadNumber(x, ref i);
                var ny = ReadNumber(y, ref j);
                var compared = nx.CompareTo(ny);
                if (compared != 0)
                {
                    return compared;
                }

                continue;
            }

            var letterCompared = char.ToUpperInvariant(cx).CompareTo(char.ToUpperInvariant(cy));
            if (letterCompared != 0)
            {
                return letterCompared;
            }

            i++;
            j++;
        }

        return (x.Length - i).CompareTo(y.Length - j);
    }

    /// <summary>Reads the run of digits at <paramref name="s"/>[<paramref name="at"/>] as a number.</summary>
    private static long ReadNumber(string s, ref int at)
    {
        var start = at;
        while (at < s.Length && char.IsDigit(s[at]))
        {
            at++;
        }

        // Long is plenty for a page number; overflow falls back to the
        // run's length, which still orders sensibly.
        return long.TryParse(s[start..at], out var value)
            ? value
            : at - start;
    }
}
