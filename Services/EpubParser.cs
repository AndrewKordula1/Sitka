// EpubParser.cs — reads EPUB 2 / EPUB 3 files with no external library.
//
// The EPUB is a ZIP: META-INF/container.xml points at the OPF package
// document, which carries the Dublin Core metadata, the manifest (every file
// in the book) and the spine (reading order). The whole archive is extracted
// into a per-book folder so the reader can load its XHTML directly.
// Plain .NET only — no WinUI / Windows.UI types in this file.

using System.IO.Compression;
using System.Xml.Linq;

using Sitka.Models;

namespace Sitka.Services;

/// <summary>Parses an EPUB file (EPUB 2 with NCX, or EPUB 3 with a nav document) into a <see cref="Book"/>.</summary>
public static class EpubParser
{
    private static readonly XNamespace Dc = "http://purl.org/dc/elements/1.1/";
    private static readonly XNamespace Opf = "http://www.idpf.org/2007/opf";
    private static readonly XNamespace Ops = "http://www.idpf.org/2007/ops";
    private static readonly XNamespace Xhtml = "http://www.w3.org/1999/xhtml";
    private static readonly XNamespace Ncx = "http://www.daisy.org/z3986/2005/ncx/";

    /// <summary>Loads the EPUB at <paramref name="path"/> into a <see cref="Book"/>.</summary>
    /// <exception cref="IOException">
    /// Thrown when the file is not a ZIP archive at all.
    /// </exception>
    public static Task<Book> LoadAsync(string path)
    {
        return Task.Run(() => Load(path));
    }

    private static Book Load(string path)
    {
        var fallbackTitle = Path.GetFileNameWithoutExtension(path);
        var contentFolder = BookLoader.TempFolderFor(path);

        ZipArchive archive;
        try
        {
            archive = ZipFile.OpenRead(path);
        }
        catch (InvalidDataException ex)
        {
            throw new IOException($"The file '{path}' is not a valid EPUB (not a ZIP archive).", ex);
        }

        using (archive)
        {
            // DRM first: a protected book must fail with a clear message,
            // not a confusing parse error (and not a title-only fallback).
            ThrowIfDrm(archive);

            // Extract everything first, so a malformed OPF still leaves a
            // browsable folder behind, then parse the package document.
            PrepareFolder(contentFolder);
            ExtractArchive(archive, contentFolder);

            try
            {
                return ParsePackage(path, archive, contentFolder);
            }
            catch (Exception ex) when (ex is not IOException)
            {
                // A malformed EPUB must not crash the app: fall back to the
                // file name as the title and an empty table of contents.
                return new Book
                {
                    Title = fallbackTitle,
                    Format = "EPUB",
                    SourcePath = path,
                    ContentFolder = contentFolder,
                };
            }
        }
    }

    /// <summary>
    /// DRM check. META-INF/rights.xml is always DRM (Adobe ADEPT).
    /// META-INF/encryption.xml is also used for IDPF font obfuscation,
    /// which is NOT DRM — the book still opens, only the embedded fonts
    /// stay obfuscated — so that file counts as DRM only when it encrypts
    /// something other than fonts. Throws
    /// <see cref="NotSupportedException"/> with a plain message the UI
    /// shows as-is.
    /// </summary>
    private static void ThrowIfDrm(ZipArchive archive)
    {
        if (archive.GetEntry("META-INF/rights.xml") is not null)
        {
            throw new NotSupportedException(
                "This book is protected by DRM and can't be opened.");
        }

        var encryptionEntry = archive.GetEntry("META-INF/encryption.xml");
        if (encryptionEntry is null)
        {
            return;
        }

        const string fontObfuscation = "http://www.idpf.org/2008/embedding";
        try
        {
            XDocument doc;
            using (var stream = encryptionEntry.Open())
            {
                doc = XDocument.Load(stream);
            }

            var algorithms = doc.Descendants()
                .Where(e => string.Equals(e.Name.LocalName, "EncryptionMethod", StringComparison.Ordinal))
                .Select(e => e.Attribute("Algorithm")?.Value ?? "")
                .ToList();

            // No EncryptionMethod entries at all: nothing is actually
            // encrypted, so the book opens. Only font obfuscation: the
            // book opens too. Anything else encrypted: DRM.
            if (algorithms.Count > 0 && algorithms.Any(a =>
                !string.Equals(a, fontObfuscation, StringComparison.OrdinalIgnoreCase)))
            {
                throw new NotSupportedException(
                    "This book is protected by DRM and can't be opened.");
            }
        }
        catch (NotSupportedException)
        {
            throw;
        }
        catch (Exception ex) when (ex is System.Xml.XmlException or InvalidOperationException)
        {
            // An unreadable encryption.xml is treated as DRM rather than
            // letting the book fail later with a confusing parse error.
            throw new NotSupportedException(
                "This book is protected by DRM and can't be opened.", ex);
        }
    }

    private static Book ParsePackage(string path, ZipArchive archive, string contentFolder)
    {
        var opfZipPath = FindOpfPath(archive)
            ?? throw new IOException($"The EPUB '{path}' has no OPF package document (META-INF/container.xml is missing or has no rootfile).");
        var opfEntry = archive.GetEntry(opfZipPath)
            ?? throw new IOException($"The EPUB '{path}' lists OPF file '{opfZipPath}' in container.xml, but it is not in the archive.");

        XDocument opf;
        using (var stream = opfEntry.Open())
        {
            opf = XDocument.Load(stream);
        }

        var opfFolder = ZipFolderOf(opfZipPath); // e.g. "OEBPS", or "" at the root
        var package = opf.Root
            ?? throw new IOException($"The EPUB '{path}' has an empty OPF document.");

        // ---- Metadata (Dublin Core) ------------------------------------
        var metadata = package.Element(Opf + "metadata") ?? package.Element("metadata");
        string? TitleOf(string localName)
        {
            var value = metadata?.Elements(Dc + localName).FirstOrDefault()?.Value.Trim();
            return string.IsNullOrEmpty(value) ? null : value;
        }

        var title = TitleOf("title") ?? Path.GetFileNameWithoutExtension(path);
        var authors = metadata?.Elements(Dc + "creator")
            .Select(e => e.Value.Trim())
            .Where(v => v.Length > 0)
            .ToList() ?? new List<string>();

        // ---- Manifest ----------------------------------------------------
        // id -> (zip path of the file, media type, properties)
        var manifest = new Dictionary<string, (string Href, string MediaType, string Properties)>(
            StringComparer.Ordinal);
        var manifestEl = package.Element(Opf + "manifest") ?? package.Element("manifest");
        foreach (var item in manifestEl?.Elements() ?? Enumerable.Empty<XElement>())
        {
            var id = (string?)item.Attribute("id");
            var href = (string?)item.Attribute("href");
            if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(href))
            {
                continue;
            }

            manifest[id] = (
                ResolveZipPath(opfFolder, href),
                (string?)item.Attribute("media-type") ?? "",
                (string?)item.Attribute("properties") ?? "");
        }

        // ---- Spine (reading order) ---------------------------------------
        var spineEl = package.Element(Opf + "spine") ?? package.Element("spine");
        var spineIds = (spineEl?.Elements() ?? Enumerable.Empty<XElement>())
            .Where(e => (string?)e.Attribute("linear") != "no")
            .Select(e => (string?)e.Attribute("idref"))
            .Where(id => id is not null)
            .Select(id => id!)
            .ToList();

        // ---- Table of contents -------------------------------------------
        var toc = ReadNavToc(archive, manifest, opfFolder)
            ?? ReadNcxToc(archive, manifest, opfFolder)
            ?? new List<TocEntry>();

        // Map a content file (zip path, no fragment) to its TOC title, so
        // spine items can be titled from the TOC.
        var tocTitles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        CollectTocTitles(toc, tocTitles);

        // ---- Chapters ------------------------------------------------------
        var chapters = new List<Chapter>();
        foreach (var id in spineIds)
        {
            if (!manifest.TryGetValue(id, out var item))
            {
                continue;
            }

            var fileName = ToContentRelativePath(contentFolder, item.Href);
            chapters.Add(new Chapter
            {
                Id = id,
                Title = tocTitles.TryGetValue(NormalizeZipPath(item.Href), out var tocTitle)
                    ? tocTitle
                    : Path.GetFileName(item.Href),
                FileName = fileName,
            });
        }

        var book = new Book
        {
            Title = title,
            Authors = authors,
            Publisher = TitleOf("publisher"),
            Description = TitleOf("description"),
            Language = TitleOf("language"),
            Identifier = TitleOf("identifier"),
            Format = "EPUB",
            SourcePath = path,
            ContentFolder = contentFolder,
            TableOfContents = toc,
            Chapters = chapters,
            StartHref = chapters.Count > 0 ? chapters[0].FileName : null,
            OpfPath = ToContentRelativePath(contentFolder, opfZipPath),
        };

        // ---- Cover ---------------------------------------------------------
        var coverZipPath = FindCoverZipPath(package, manifest, opfFolder);
        if (coverZipPath is not null)
        {
            var coverDiskPath = Path.Combine(contentFolder, ToDiskPath(coverZipPath));
            if (File.Exists(coverDiskPath))
            {
                var extension = Path.GetExtension(coverZipPath);
                if (string.IsNullOrEmpty(extension))
                {
                    extension = ".jpg";
                }

                Directory.CreateDirectory(AppData.CoversFolder);
                var storedCover = BookLoader.CoverPathFor(path, extension);
                File.Copy(coverDiskPath, storedCover, overwrite: true);
                book.CoverPath = storedCover;
                book.CoverImage = File.ReadAllBytes(storedCover);
            }
        }

        return book;
    }

    // ---- container.xml ----------------------------------------------------

    /// <summary>Finds the OPF path from META-INF/container.xml.</summary>
    private static string? FindOpfPath(ZipArchive archive)
    {
        var container = archive.GetEntry("META-INF/container.xml");
        if (container is null)
        {
            return null;
        }

        XDocument doc;
        using (var stream = container.Open())
        {
            doc = XDocument.Load(stream);
        }

        // container.xml uses its own default namespace; match by local name.
        var rootfiles = doc.Descendants()
            .Where(e => e.Name.LocalName == "rootfile")
            .ToList();
        var preferred = rootfiles.FirstOrDefault(e =>
            (string?)e.Attribute("media-type") == "application/oebps-package+xml");
        var chosen = preferred ?? rootfiles.FirstOrDefault();
        return (string?)chosen?.Attribute("full-path");
    }

    // ---- Cover ------------------------------------------------------------

    /// <summary>
    /// Finds the cover image's zip path: prefer a manifest item whose
    /// properties contain "cover-image", then a &lt;meta name="cover"&gt;
    /// pointing at a manifest id, then a guide &lt;reference type="cover"&gt;.
    /// </summary>
    private static string? FindCoverZipPath(
        XElement package,
        Dictionary<string, (string Href, string MediaType, string Properties)> manifest,
        string opfFolder)
    {
        foreach (var item in manifest.Values)
        {
            if (HasProperty(item.Properties, "cover-image"))
            {
                return item.Href;
            }
        }

        var metadata = package.Element(Opf + "metadata") ?? package.Element("metadata");
        var coverMeta = metadata?.Elements()
            .FirstOrDefault(e => e.Name.LocalName == "meta"
                && (string?)e.Attribute("name") == "cover");
        if (coverMeta is not null
            && (string?)coverMeta.Attribute("content") is string coverId
            && manifest.TryGetValue(coverId, out var coverItem))
        {
            return coverItem.Href;
        }

        var guide = package.Element(Opf + "guide") ?? package.Element("guide");
        var reference = guide?.Elements()
            .FirstOrDefault(e => e.Name.LocalName == "reference"
                && (string?)e.Attribute("type") == "cover");
        if (reference is not null
            && (string?)reference.Attribute("href") is string guideHref)
        {
            return ResolveZipPath(opfFolder, guideHref);
        }

        return null;
    }

    private static bool HasProperty(string properties, string wanted)
    {
        return properties.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Any(p => string.Equals(p, wanted, StringComparison.OrdinalIgnoreCase));
    }

    // ---- EPUB 3 nav TOC ---------------------------------------------------

    /// <summary>
    /// Parses the EPUB 3 nav document (the manifest item with properties
    /// containing "nav"): its &lt;nav epub:type="toc"&gt; ordered list,
    /// recursively, into TOC entries. Returns null when there is no nav doc.
    /// </summary>
    private static List<TocEntry>? ReadNavToc(
        ZipArchive archive,
        Dictionary<string, (string Href, string MediaType, string Properties)> manifest,
        string opfFolder)
    {
        var navItem = manifest.Values.FirstOrDefault(i => HasProperty(i.Properties, "nav"));
        if (navItem.Href is null)
        {
            return null;
        }

        var navEntry = archive.GetEntry(navItem.Href);
        if (navEntry is null)
        {
            return null;
        }

        XDocument navDoc;
        using (var stream = navEntry.Open())
        {
            navDoc = XDocument.Load(stream);
        }

        var navFolder = ZipFolderOf(navItem.Href);
        var nav = navDoc.Descendants(Xhtml + "nav")
            .FirstOrDefault(e => (string?)e.Attribute(Ops + "type") == "toc")
            ?? navDoc.Descendants(Xhtml + "nav").FirstOrDefault();
        var list = nav?.Element(Xhtml + "ol");
        if (list is null)
        {
            return null;
        }

        return ReadNavList(list, navFolder, level: 0);
    }

    private static List<TocEntry> ReadNavList(XElement ol, string navFolder, int level)
    {
        var entries = new List<TocEntry>();
        foreach (var li in ol.Elements(Xhtml + "li"))
        {
            var link = li.Element(Xhtml + "a");
            var entry = new TocEntry
            {
                Title = (link?.Value ?? "").Trim(),
                Href = link is null ? null : ResolveHref(navFolder, (string?)link.Attribute("href") ?? ""),
                Level = level,
            };

            var childList = li.Element(Xhtml + "ol");
            if (childList is not null)
            {
                entry.Children = ReadNavList(childList, navFolder, level + 1);
            }

            if (entry.Title.Length > 0 || entry.Children.Count > 0)
            {
                entries.Add(entry);
            }
        }

        return entries;
    }

    // ---- EPUB 2 NCX TOC ---------------------------------------------------

    /// <summary>
    /// Parses the EPUB 2 NCX (media-type application/x-dtbncx+xml):
    /// &lt;navMap&gt;/&lt;navPoint&gt; recursively. Returns null when there
    /// is no NCX.
    /// </summary>
    private static List<TocEntry>? ReadNcxToc(
        ZipArchive archive,
        Dictionary<string, (string Href, string MediaType, string Properties)> manifest,
        string opfFolder)
    {
        var ncxItem = manifest.Values.FirstOrDefault(i =>
            string.Equals(i.MediaType, "application/x-dtbncx+xml", StringComparison.OrdinalIgnoreCase));
        if (ncxItem.Href is null)
        {
            return null;
        }

        var ncxEntry = archive.GetEntry(ncxItem.Href);
        if (ncxEntry is null)
        {
            return null;
        }

        XDocument ncx;
        using (var stream = ncxEntry.Open())
        {
            ncx = XDocument.Load(stream);
        }

        var ncxFolder = ZipFolderOf(ncxItem.Href);
        var navMap = ncx.Descendants(Ncx + "navMap").FirstOrDefault()
            ?? ncx.Descendants().FirstOrDefault(e => e.Name.LocalName == "navMap");
        if (navMap is null)
        {
            return null;
        }

        return ReadNavPoints(navMap, ncxFolder, level: 0);
    }

    private static List<TocEntry> ReadNavPoints(XElement parent, string ncxFolder, int level)
    {
        var entries = new List<TocEntry>();
        var points = parent.Elements()
            .Where(e => e.Name.LocalName == "navPoint")
            .ToList();
        foreach (var point in points)
        {
            var label = point.Elements()
                .FirstOrDefault(e => e.Name.LocalName == "navLabel")
                ?.Elements().FirstOrDefault(e => e.Name.LocalName == "text");
            var content = point.Elements()
                .FirstOrDefault(e => e.Name.LocalName == "content");
            var entry = new TocEntry
            {
                Title = (label?.Value ?? "").Trim(),
                Href = content is null ? null : ResolveHref(ncxFolder, (string?)content.Attribute("src") ?? ""),
                Level = level,
                Children = ReadNavPoints(point, ncxFolder, level + 1),
            };

            if (entry.Title.Length > 0 || entry.Children.Count > 0)
            {
                entries.Add(entry);
            }
        }

        return entries;
    }

    private static void CollectTocTitles(List<TocEntry> entries, Dictionary<string, string> byPath)
    {
        foreach (var entry in entries)
        {
            if (entry.Href is not null)
            {
                var path = StripFragment(entry.Href);
                if (!byPath.ContainsKey(path))
                {
                    byPath[path] = entry.Title;
                }
            }

            CollectTocTitles(entry.Children, byPath);
        }
    }

    // ---- Path helpers -----------------------------------------------------
    // Zip paths always use forward slashes; disk paths use the OS separator.
    // Hrefs are resolved relative to the folder of the file that holds them.

    /// <summary>Resolves <paramref name="href"/> against a zip folder, keeping any #fragment.</summary>
    private static string ResolveHref(string folder, string href)
    {
        var fragment = "";
        var hash = href.IndexOf('#');
        if (hash >= 0)
        {
            fragment = href[hash..];
            href = href[..hash];
        }

        if (href.Length == 0)
        {
            return fragment;
        }

        return ResolveZipPath(folder, href) + fragment;
    }

    /// <summary>Resolves a relative zip path against a zip folder (both '/'-separated).</summary>
    private static string ResolveZipPath(string folder, string relative)
    {
        relative = Uri.UnescapeDataString(relative.Replace('\\', '/'));
        if (relative.StartsWith('/'))
        {
            return NormalizeZipPath(relative.TrimStart('/'));
        }

        var combined = folder.Length == 0 ? relative : folder + "/" + relative;
        return NormalizeZipPath(combined);
    }

    /// <summary>Normalizes a zip path, resolving "." and ".." segments.</summary>
    private static string NormalizeZipPath(string path)
    {
        var parts = new List<string>();
        foreach (var part in path.Replace('\\', '/').Split('/'))
        {
            if (part is "" or ".")
            {
                continue;
            }

            if (part == "..")
            {
                if (parts.Count > 0)
                {
                    parts.RemoveAt(parts.Count - 1);
                }

                continue;
            }

            parts.Add(part);
        }

        return string.Join("/", parts);
    }

    private static string ZipFolderOf(string zipPath)
    {
        var slash = zipPath.LastIndexOf('/');
        return slash < 0 ? "" : zipPath[..slash];
    }

    private static string StripFragment(string href)
    {
        var hash = href.IndexOf('#');
        return hash < 0 ? href : href[..hash];
    }

    /// <summary>Converts a zip path to a path relative to the content folder, with OS separators.</summary>
    private static string ToContentRelativePath(string contentFolder, string zipPath)
    {
        var diskPath = Path.GetFullPath(Path.Combine(contentFolder, ToDiskPath(zipPath)));
        return Path.GetRelativePath(contentFolder, diskPath);
    }

    private static string ToDiskPath(string zipPath) => zipPath.Replace('/', Path.DirectorySeparatorChar);

    // ---- Extraction -------------------------------------------------------

    private static void PrepareFolder(string folder)
    {
        if (Directory.Exists(folder))
        {
            Directory.Delete(folder, recursive: true);
        }

        Directory.CreateDirectory(folder);
    }

    /// <summary>Extracts every archive entry under <paramref name="folder"/>, skipping entries that would escape it.</summary>
    private static void ExtractArchive(ZipArchive archive, string folder)
    {
        var folderFull = Path.GetFullPath(folder);
        foreach (var entry in archive.Entries)
        {
            if (entry.FullName.EndsWith('/'))
            {
                continue; // directory entry
            }

            var target = Path.GetFullPath(Path.Combine(folder, ToDiskPath(entry.FullName)));
            if (!target.StartsWith(folderFull + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            {
                continue; // would escape the content folder ("../" in the name)
            }

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            entry.ExtractToFile(target, overwrite: true);
        }
    }
}
