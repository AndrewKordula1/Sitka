using System.Xml.Linq;

namespace Sitka.Services;

/// <summary>
/// One item from an OPDS catalog feed: either a downloadable book
/// (<see cref="AcquisitionUrl"/> set) or a sub-catalog to browse into
/// (<see cref="CatalogUrl"/> set).
/// </summary>
public sealed class OpdsEntry
{
    public required string Title { get; set; }
    public List<string> Authors { get; set; } = new();
    public string? Summary { get; set; }
    public string? AcquisitionUrl { get; set; }
    public string? MimeType { get; set; }
    public string? CoverUrl { get; set; }

    /// <summary>
    /// Href of a sub-catalog feed, when this entry is a section to browse
    /// into rather than a book.
    /// </summary>
    public string? CatalogUrl { get; set; }
}

/// <summary>
/// Browsing and downloading from OPDS catalogs (the open standard behind
/// Project Gutenberg, Feedbooks, Standard Ebooks and similar free catalogs).
/// A catalog is an Atom feed: <c>&lt;entry&gt;</c> elements in the Atom
/// namespace (<c>http://www.w3.org/2005/Atom</c>), with OPDS link relations
/// in the <c>http://opds-spec.org/2010/catalog</c> namespace. Parsing is
/// done by element local name, so feeds that omit the namespace (or mix
/// the two) still parse.
///
/// <see cref="FetchCatalogAsync"/> throws on failure (network, HTTP or
/// parse), so a caller can tell a broken catalog from an empty one.
/// <see cref="DownloadAsync"/> may throw <see cref="IOException"/> or
/// <see cref="HttpRequestException"/>.
/// </summary>
public static class OpdsService
{
    // OPDS link relations (full URIs, per the OPDS 1.2 spec).
    private const string RelAcquisition = "http://opds-spec.org/acquisition";
    private const string RelImage = "http://opds-spec.org/image";
    private const string RelImageThumbnail = "http://opds-spec.org/image/thumbnail";
    private const string RelSubsection = "subsection";

    private const string EpubMimeType = "application/epub+zip";
    private const string AtomCatalogMimeType = "application/atom+xml;profile=opds-catalog";

    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(30),
    };

    static OpdsService()
    {
        // Identify as a browser: some catalogs reject default .NET clients.
        Http.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 " +
            "(KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36 Sitka/1.0");
    }

    /// <summary>
    /// Fetches the OPDS catalog at <paramref name="url"/> and returns its
    /// entries. Relative link hrefs are resolved against the feed URL.
    /// Throws <see cref="HttpRequestException"/> on a network or HTTP
    /// failure and <see cref="System.Xml.XmlException"/> on malformed
    /// XML: an empty list means the catalog genuinely had no entries.
    /// (This used to swallow every failure into an empty list, which
    /// made a wrong URL or a dead server indistinguishable from an
    /// empty catalog.)
    /// </summary>
    public static async Task<List<OpdsEntry>> FetchCatalogAsync(string url)
    {
        var entries = new List<OpdsEntry>();

        using HttpResponseMessage response = await Http.GetAsync(url).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        string xml = await response.Content.ReadAsStringAsync().ConfigureAwait(false);

        XDocument doc = XDocument.Parse(xml);
        if (doc.Root is null)
        {
            return entries;
        }

        var feedUri = new Uri(url);

        foreach (XElement entryEl in doc.Root.Elements().Where(e => e.Name.LocalName == "entry"))
        {
            OpdsEntry? entry = ParseEntry(entryEl, feedUri);
            if (entry is not null)
            {
                entries.Add(entry);
            }
        }

        return entries;
    }

    /// <summary>
    /// Downloads the book behind <paramref name="entry"/> into
    /// <paramref name="destFolder"/> and returns the saved file path.
    /// The file name comes from the acquisition URL when it carries one,
    /// otherwise from the entry title plus ".epub" (or ".pdf" when the
    /// acquisition MIME type says PDF).
    /// Throws <see cref="HttpRequestException"/> on download failure and
    /// <see cref="IOException"/> on file errors. Throws
    /// <see cref="InvalidOperationException"/> if the entry has no
    /// acquisition URL (e.g. it is a sub-catalog, not a book).
    /// </summary>
    public static async Task<string> DownloadAsync(OpdsEntry entry, string destFolder)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentException.ThrowIfNullOrWhiteSpace(destFolder);

        if (string.IsNullOrWhiteSpace(entry.AcquisitionUrl))
        {
            throw new InvalidOperationException(
                $"OPDS entry '{entry.Title}' has no acquisition URL to download.");
        }

        Directory.CreateDirectory(destFolder);

        string fileName = FileNameFor(entry);
        string destPath = Path.Combine(destFolder, fileName);

        using HttpResponseMessage response = await Http.GetAsync(
            entry.AcquisitionUrl, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        await using Stream content = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
        await using FileStream file = File.Create(destPath);
        await content.CopyToAsync(file).ConfigureAwait(false);

        return destPath;
    }

    private static OpdsEntry? ParseEntry(XElement entryEl, Uri feedUri)
    {
        string title = ChildText(entryEl, "title")?.Trim() ?? "";
        if (title.Length == 0)
        {
            return null;
        }

        var entry = new OpdsEntry { Title = title };

        // Authors: <author><name>…</name></author>, one per author.
        foreach (XElement authorEl in entryEl.Elements().Where(e => e.Name.LocalName == "author"))
        {
            string? name = ChildText(authorEl, "name")?.Trim();
            if (!string.IsNullOrEmpty(name))
            {
                entry.Authors.Add(name);
            }
        }

        // <summary> preferred; <content> as fallback.
        entry.Summary = ChildText(entryEl, "summary")?.Trim()
            ?? ChildText(entryEl, "content")?.Trim();

        string? thumbnailUrl = null;

        foreach (XElement link in entryEl.Elements().Where(e => e.Name.LocalName == "link"))
        {
            string? rel = link.Attribute("rel")?.Value;
            string? type = link.Attribute("type")?.Value;
            string? href = link.Attribute("href")?.Value;
            if (string.IsNullOrWhiteSpace(href))
            {
                continue;
            }

            string absoluteHref = Resolve(feedUri, href);

            if (IsAcquisitionLink(rel, type))
            {
                // Prefer the EPUB acquisition; keep the first acquisition
                // link of any other type only as a fallback.
                if (entry.AcquisitionUrl is null
                    || string.Equals(type, EpubMimeType, StringComparison.OrdinalIgnoreCase))
                {
                    entry.AcquisitionUrl = absoluteHref;
                    entry.MimeType = type;
                }
            }
            else if (rel == RelImage)
            {
                entry.CoverUrl = absoluteHref;
            }
            else if (rel == RelImageThumbnail)
            {
                thumbnailUrl ??= absoluteHref;
            }
            else if (rel == RelSubsection && IsCatalogType(type))
            {
                entry.CatalogUrl = absoluteHref;
            }
        }

        // Full-size cover wins; fall back to the thumbnail.
        entry.CoverUrl ??= thumbnailUrl;

        return entry;
    }

    /// <summary>
    /// An acquisition link: the OPDS acquisition relation (or the bare
    /// "acquisition" shorthand some feeds use), any MIME type.
    /// </summary>
    private static bool IsAcquisitionLink(string? rel, string? type) =>
        rel == RelAcquisition || rel == "acquisition";

    /// <summary>A sub-catalog link: rel="subsection" with an Atom catalog type.</summary>
    private static bool IsCatalogType(string? type) =>
        type is not null
        && (type.Equals(AtomCatalogMimeType, StringComparison.OrdinalIgnoreCase)
            || type.StartsWith("application/atom+xml", StringComparison.OrdinalIgnoreCase));

    /// <summary>Text of the first direct child element with the given local name, if any.</summary>
    private static string? ChildText(XElement parent, string localName) =>
        parent.Elements().FirstOrDefault(e => e.Name.LocalName == localName)?.Value;

    private static string Resolve(Uri feedUri, string href)
    {
        try
        {
            return new Uri(feedUri, href).ToString();
        }
        catch (UriFormatException)
        {
            return href;
        }
    }

    private static string FileNameFor(OpdsEntry entry)
    {
        // Prefer the file name carried by the acquisition URL itself.
        if (Uri.TryCreate(entry.AcquisitionUrl, UriKind.Absolute, out Uri? uri))
        {
            string fromUrl = Path.GetFileName(uri.LocalPath);
            if (!string.IsNullOrWhiteSpace(fromUrl) && fromUrl.Contains('.'))
            {
                return SanitizeFileName(fromUrl);
            }
        }

        string extension = entry.MimeType?.Contains("pdf", StringComparison.OrdinalIgnoreCase) == true
            ? ".pdf"
            : ".epub";
        return SanitizeFileName(entry.Title) + extension;
    }

    private static string SanitizeFileName(string name)
    {
        foreach (char c in Path.GetInvalidFileNameChars())
        {
            name = name.Replace(c, '_');
        }

        name = name.Trim();
        return name.Length == 0 ? "book" : name;
    }
}
