// Fb2Parser.cs — reads FictionBook 2.0 (.fb2) with no external library.
//
// An FB2 file is a single XML document: <description> holds the metadata
// (title-info, publish-info, coverpage), <body> holds the text as nested
// <section> elements, and <binary> elements hold base64-encoded images.
// The body is converted to HTML and written as index.html into a per-book
// folder so the reader can load it directly.
// Plain .NET only — no WinUI / Windows.UI types in this file.

using System.Net;
using System.Text;
using System.Xml.Linq;

using Sitka.Models;

namespace Sitka.Services;

/// <summary>Parses a FictionBook 2.0 file into a <see cref="Book"/>.</summary>
public static class Fb2Parser
{
    /// <summary>Loads the FB2 file at <paramref name="path"/> into a <see cref="Book"/>.</summary>
    /// <exception cref="IOException">Thrown when the file is not valid FB2 XML.</exception>
    public static Task<Book> LoadAsync(string path)
    {
        return Task.Run(() => Load(path));
    }

    private static Book Load(string path)
    {
        XDocument doc;
        try
        {
            doc = XDocument.Load(path);
        }
        catch (Exception ex) when (ex is System.Xml.XmlException or IOException)
        {
            throw new IOException($"The file '{path}' is not a valid FictionBook file ({ex.Message}).", ex);
        }

        var root = doc.Root;
        if (root is null || !string.Equals(root.Name.LocalName, "FictionBook", StringComparison.OrdinalIgnoreCase))
        {
            throw new IOException($"The file '{path}' is not a FictionBook file (root element is not FictionBook).");
        }

        // Element lookup is by local name, so files with the FB2 namespace
        // (http://www.gribuser.ru/xml/fictionbook/2.0) and files with no
        // namespace at all are both handled.
        var description = Child(root, "description");
        var titleInfo = description is null ? null : Child(description, "title-info");
        var publishInfo = description is null ? null : Child(description, "publish-info");

        // ---- Metadata -------------------------------------------------------
        var title = TextOf(Child(titleInfo, "book-title"))
            ?? Path.GetFileNameWithoutExtension(path);

        var authors = new List<string>();
        if (titleInfo is not null)
        {
            foreach (var author in Children(titleInfo, "author"))
            {
                var parts = new[]
                {
                    TextOf(Child(author, "first-name")),
                    TextOf(Child(author, "middle-name")),
                    TextOf(Child(author, "last-name")),
                    TextOf(Child(author, "nickname")),
                };
                var name = string.Join(" ", parts.Where(p => !string.IsNullOrWhiteSpace(p)));
                if (name.Length > 0)
                {
                    authors.Add(name);
                }
            }
        }

        var descriptionText = titleInfo is null
            ? null
            : PlainText(Child(titleInfo, "annotation"));
        var language = TextOf(Child(titleInfo, "lang"));
        var publisher = publishInfo is null ? null : TextOf(Child(publishInfo, "publisher"));

        // ---- Embedded images --------------------------------------------------
        // id -> file name written into the content folder.
        var contentFolder = BookLoader.TempFolderFor(path);
        if (Directory.Exists(contentFolder))
        {
            Directory.Delete(contentFolder, recursive: true);
        }

        Directory.CreateDirectory(contentFolder);

        var imageFiles = new Dictionary<string, string>(StringComparer.Ordinal);
        var imageBytes = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var binary in Children(root, "binary"))
        {
            var id = (string?)binary.Attribute("id");
            if (string.IsNullOrEmpty(id))
            {
                continue;
            }

            var contentType = (string?)binary.Attribute("content-type") ?? "";
            byte[] bytes;
            try
            {
                bytes = Convert.FromBase64String(binary.Value);
            }
            catch (FormatException)
            {
                continue; // corrupt image data; skip it
            }

            var extension = ExtensionForContentType(contentType);
            var fileName = SafeFileName(id);
            if (!fileName.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
            {
                fileName += extension;
            }
            try
            {
                File.WriteAllBytes(Path.Combine(contentFolder, fileName), bytes);
            }
            catch (IOException)
            {
                continue;
            }

            imageFiles[id] = fileName;
            imageBytes[id] = bytes;
        }

        // ---- Body -> HTML -------------------------------------------------------
        var bodies = Children(root, "body").ToList();
        var html = new StringBuilder();
        html.Append("<!DOCTYPE html>\n<html><head><meta charset=\"utf-8\">\n");
        html.Append("<style>body{font-family:serif;line-height:1.5} ");
        html.Append(".poem{margin:1em 0} .stanza{margin-bottom:.6em} ");
        html.Append("p.verse{margin:0 0 0 1.5em} blockquote{margin:1em 2em;color:#555} ");
        html.Append("img{max-width:100%} .text-author{text-align:right;font-style:italic}</style>\n");
        html.Append("</head>\n<body>\n");

        var chapters = new List<Chapter>();
        var toc = new List<TocEntry>();
        var sectionNumber = 0;
        foreach (var body in bodies)
        {
            // The first <body> is the book itself; further bodies are notes
            // or appendices, converted the same way but not chaptered.
            var isMainBody = body == bodies[0];
            foreach (var section in Children(body, "section"))
            {
                sectionNumber++;
                var anchor = $"section-{sectionNumber}";
                var sectionTitle = SectionTitle(section) ?? $"Section {sectionNumber}";
                if (isMainBody)
                {
                    chapters.Add(new Chapter
                    {
                        Id = anchor,
                        Title = sectionTitle,
                        FileName = "index.html",
                    });
                    toc.Add(new TocEntry
                    {
                        Title = sectionTitle,
                        Href = $"index.html#{anchor}",
                        Level = 0,
                    });
                }

                ConvertSection(section, html, imageFiles, depth: 1, anchor);
            }

            // A body with loose paragraphs but no sections still gets rendered.
            if (!Children(body, "section").Any())
            {
                foreach (var child in body.Elements())
                {
                    ConvertNode(child, html, imageFiles, depth: 1);
                }
            }
        }

        html.Append("</body></html>\n");
        File.WriteAllText(
            Path.Combine(contentFolder, "index.html"), html.ToString(),
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        var book = new Book
        {
            Title = title,
            Authors = authors,
            Publisher = publisher,
            Description = descriptionText,
            Language = language,
            Format = "FB2",
            SourcePath = path,
            ContentFolder = contentFolder,
            TableOfContents = toc,
            Chapters = chapters,
            StartHref = "index.html",
        };

        // ---- Cover ------------------------------------------------------------
        var coverHref = CoverImageHref(titleInfo);
        if (coverHref is not null
            && imageFiles.TryGetValue(coverHref, out var coverFile)
            && imageBytes.TryGetValue(coverHref, out var coverBytes))
        {
            var extension = Path.GetExtension(coverFile);
            Directory.CreateDirectory(AppData.CoversFolder);
            var storedCover = BookLoader.CoverPathFor(path, extension);
            File.WriteAllBytes(storedCover, coverBytes);
            book.CoverPath = storedCover;
            book.CoverImage = coverBytes;
        }

        return book;
    }

    /// <summary>The id (without '#') of the coverpage image, if any.</summary>
    private static string? CoverImageHref(XElement? titleInfo)
    {
        var coverpage = titleInfo is null ? null : Child(titleInfo, "coverpage");
        var image = coverpage is null ? null : Child(coverpage, "image");
        var href = image is null ? null : HrefOf(image);
        return href is not null && href.StartsWith('#') ? href[1..] : href;
    }

    // ---- HTML conversion ----------------------------------------------------

    /// <summary>Converts a &lt;section&gt; (and its nested sections) to HTML.</summary>
    private static void ConvertSection(
        XElement section, StringBuilder html,
        Dictionary<string, string> imageFiles, int depth, string? anchor)
    {
        html.Append("<section");
        if (anchor is not null)
        {
            html.Append(" id=\"").Append(anchor).Append('"');
        }

        html.Append(">\n");

        var titleEl = Child(section, "title");
        if (titleEl is not null)
        {
            var level = Math.Min(6, depth + 1); // depth 1 -> h2, depth 2 -> h3, ...
            html.Append("<h").Append(level).Append('>');
            ConvertInline(titleEl, html, imageFiles);
            html.Append("</h").Append(level).Append(">\n");
        }

        foreach (var child in section.Elements())
        {
            if (string.Equals(child.Name.LocalName, "title", StringComparison.Ordinal))
            {
                continue; // already rendered above
            }

            if (string.Equals(child.Name.LocalName, "section", StringComparison.Ordinal))
            {
                ConvertSection(child, html, imageFiles, depth + 1, anchor: null);
            }
            else
            {
                ConvertNode(child, html, imageFiles, depth);
            }
        }

        html.Append("</section>\n");
    }

    /// <summary>Converts one FB2 block element to HTML.</summary>
    private static void ConvertNode(
        XElement element, StringBuilder html,
        Dictionary<string, string> imageFiles, int depth)
    {
        switch (element.Name.LocalName)
        {
            case "p":
                html.Append("<p>");
                ConvertInline(element, html, imageFiles);
                html.Append("</p>\n");
                break;

            case "empty-line":
                html.Append("<br/>\n");
                break;

            case "subtitle":
                html.Append("<h").Append(Math.Min(6, depth + 2)).Append('>');
                ConvertInline(element, html, imageFiles);
                html.Append("</h").Append(Math.Min(6, depth + 2)).Append(">\n");
                break;

            case "cite":
                html.Append("<blockquote>");
                ConvertChildren(element, html, imageFiles, depth);
                html.Append("</blockquote>\n");
                break;

            case "epigraph":
                html.Append("<blockquote class=\"epigraph\">");
                ConvertChildren(element, html, imageFiles, depth);
                html.Append("</blockquote>\n");
                break;

            case "poem":
                html.Append("<div class=\"poem\">");
                ConvertChildren(element, html, imageFiles, depth);
                html.Append("</div>\n");
                break;

            case "stanza":
                html.Append("<div class=\"stanza\">");
                ConvertChildren(element, html, imageFiles, depth);
                html.Append("</div>\n");
                break;

            case "v":
                html.Append("<p class=\"verse\">");
                ConvertInline(element, html, imageFiles);
                html.Append("</p>\n");
                break;

            case "text-author":
                html.Append("<p class=\"text-author\">");
                ConvertInline(element, html, imageFiles);
                html.Append("</p>\n");
                break;

            case "image":
                var href = HrefOf(element);
                if (href is not null && href.StartsWith('#')
                    && imageFiles.TryGetValue(href[1..], out var file))
                {
                    html.Append("<p><img src=\"")
                        .Append(WebUtility.HtmlEncode(file))
                        .Append("\" alt=\"\"/></p>\n");
                }

                break;

            case "table":
                html.Append("<table>");
                ConvertChildren(element, html, imageFiles, depth);
                html.Append("</table>\n");
                break;

            case "tr":
                html.Append("<tr>");
                ConvertChildren(element, html, imageFiles, depth);
                html.Append("</tr>\n");
                break;

            case "th":
                html.Append("<th>");
                ConvertChildren(element, html, imageFiles, depth);
                html.Append("</th>");
                break;

            case "td":
                html.Append("<td>");
                ConvertChildren(element, html, imageFiles, depth);
                html.Append("</td>");
                break;

            case "title":
                // A stray <title> outside a section: render as a heading.
                html.Append("<h").Append(Math.Min(6, depth + 1)).Append('>');
                ConvertInline(element, html, imageFiles);
                html.Append("</h").Append(Math.Min(6, depth + 1)).Append(">\n");
                break;

            default:
                // Unknown block element: render its children.
                ConvertChildren(element, html, imageFiles, depth);
                break;
        }
    }

    private static void ConvertChildren(
        XElement element, StringBuilder html,
        Dictionary<string, string> imageFiles, int depth)
    {
        foreach (var child in element.Elements())
        {
            ConvertNode(child, html, imageFiles, depth);
        }
    }

    /// <summary>Converts the inline content of an element (text + inline tags) to HTML.</summary>
    private static void ConvertInline(
        XElement element, StringBuilder html,
        Dictionary<string, string> imageFiles)
    {
        foreach (var node in element.Nodes())
        {
            switch (node)
            {
                case XText text:
                    html.Append(WebUtility.HtmlEncode(text.Value));
                    break;

                case XElement child:
                    ConvertInlineElement(child, html, imageFiles);
                    break;
            }
        }
    }

    private static void ConvertInlineElement(
        XElement element, StringBuilder html,
        Dictionary<string, string> imageFiles)
    {
        switch (element.Name.LocalName)
        {
            case "strong":
            case "b":
                html.Append("<strong>");
                ConvertInline(element, html, imageFiles);
                html.Append("</strong>");
                break;

            case "emphasis":
            case "i":
                html.Append("<em>");
                ConvertInline(element, html, imageFiles);
                html.Append("</em>");
                break;

            case "strikethrough":
                html.Append("<s>");
                ConvertInline(element, html, imageFiles);
                html.Append("</s>");
                break;

            case "sub":
                html.Append("<sub>");
                ConvertInline(element, html, imageFiles);
                html.Append("</sub>");
                break;

            case "sup":
                html.Append("<sup>");
                ConvertInline(element, html, imageFiles);
                html.Append("</sup>");
                break;

            case "code":
                html.Append("<code>");
                ConvertInline(element, html, imageFiles);
                html.Append("</code>");
                break;

            case "a":
                var href = HrefOf(element);
                html.Append("<a href=\"")
                    .Append(WebUtility.HtmlEncode(href ?? "#"))
                    .Append("\">");
                ConvertInline(element, html, imageFiles);
                html.Append("</a>");
                break;

            case "image":
                var imageHref = HrefOf(element);
                if (imageHref is not null && imageHref.StartsWith('#')
                    && imageFiles.TryGetValue(imageHref[1..], out var file))
                {
                    html.Append("<img src=\"")
                        .Append(WebUtility.HtmlEncode(file))
                        .Append("\" alt=\"\"/>");
                }

                break;

            case "p":
                // <p> inside a <title> or similar: flatten to its text.
                ConvertInline(element, html, imageFiles);
                break;

            default:
                ConvertInline(element, html, imageFiles);
                break;
        }
    }

    // ---- Small helpers ---------------------------------------------------------

    private static string? SectionTitle(XElement section)
    {
        var titleEl = Child(section, "title");
        if (titleEl is null)
        {
            return null;
        }

        var text = PlainText(titleEl);
        return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
    }

    /// <summary>Flattens an element to plain text (all descendant text, whitespace-normalized).</summary>
    private static string? PlainText(XElement? element)
    {
        if (element is null)
        {
            return null;
        }

        var text = string.Join(" ", element.DescendantNodes()
            .OfType<XText>()
            .Select(t => t.Value.Trim())
            .Where(v => v.Length > 0));
        return text.Length == 0 ? null : text;
    }

    private static string? TextOf(XElement? element)
    {
        var text = element?.Value.Trim();
        return string.IsNullOrEmpty(text) ? null : text;
    }

    private static string? HrefOf(XElement element)
    {
        // The link is xlink:href in namespaced files, plain href otherwise.
        return element.Attributes()
            .FirstOrDefault(a => a.Name.LocalName == "href")?.Value;
    }

    private static XElement? Child(XElement? parent, string localName)
    {
        return parent?.Elements()
            .FirstOrDefault(e => string.Equals(e.Name.LocalName, localName, StringComparison.Ordinal));
    }

    private static IEnumerable<XElement> Children(XElement? parent, string localName)
    {
        return parent?.Elements()
            .Where(e => string.Equals(e.Name.LocalName, localName, StringComparison.Ordinal))
            ?? Enumerable.Empty<XElement>();
    }

    private static string ExtensionForContentType(string contentType)
    {
        return contentType.ToLowerInvariant() switch
        {
            "image/jpeg" or "image/jpg" => ".jpg",
            "image/png" => ".png",
            "image/gif" => ".gif",
            "image/webp" => ".webp",
            "image/bmp" => ".bmp",
            "image/svg+xml" => ".svg",
            _ => ".img",
        };
    }

    private static string SafeFileName(string id)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = id.Select(c => invalid.Contains(c) ? '_' : c).ToArray();
        var safe = new string(chars);
        return safe.Length == 0 ? "image" : safe;
    }
}
