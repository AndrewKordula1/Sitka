// CbzParser.cs — reads CBZ (Comic Book ZIP) files with no external library.
//
// A CBZ is a ZIP of images. The images are extracted in reading order into
// a per-book folder, and a generated index.html shows them one per page.
// Plain .NET only — no WinUI / Windows.UI types in this file.

using System.IO.Compression;
using System.Net;
using System.Text;

using Sitka.Models;

namespace Sitka.Services;

/// <summary>Parses a CBZ file (a ZIP of images) into a <see cref="Book"/>.</summary>
public static class CbzParser
{
    private static readonly string[] ImageExtensions =
    {
        ".jpg", ".jpeg", ".png", ".gif", ".webp", ".bmp",
    };

    /// <summary>Loads the CBZ at <paramref name="path"/> into a <see cref="Book"/>.</summary>
    /// <exception cref="IOException">
    /// Thrown when the file is not a ZIP archive or contains no images.
    /// </exception>
    public static Task<Book> LoadAsync(string path)
    {
        return Task.Run(() => Load(path));
    }

    private static Book Load(string path)
    {
        ZipArchive archive;
        try
        {
            archive = ZipFile.OpenRead(path);
        }
        catch (InvalidDataException ex)
        {
            throw new IOException($"The file '{path}' is not a valid CBZ (not a ZIP archive).", ex);
        }

        using (archive)
        {
            // Image entries only, in natural reading order (page9 before
            // page10): numeric runs compare numerically.
            var images = archive.Entries
                .Where(e => !string.IsNullOrEmpty(e.Name)
                    && ImageExtensions.Contains(
                        Path.GetExtension(e.Name), StringComparer.OrdinalIgnoreCase))
                .OrderBy(e => e.FullName, new NaturalComparer())
                .ToList();

            if (images.Count == 0)
            {
                throw new IOException($"The CBZ file '{path}' contains no images.");
            }

            var contentFolder = BookLoader.TempFolderFor(path);
            if (Directory.Exists(contentFolder))
            {
                Directory.Delete(contentFolder, recursive: true);
            }

            Directory.CreateDirectory(contentFolder);

            // Extract, flattening subfolders. Duplicate file names get a
            // numeric prefix so nothing is overwritten.
            var writtenNames = new List<string>(images.Count);
            var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var coverBytes = Array.Empty<byte>();
            for (var i = 0; i < images.Count; i++)
            {
                var fileName = images[i].Name;
                if (!usedNames.Add(fileName))
                {
                    fileName = $"{i + 1:D4}-{fileName}";
                    usedNames.Add(fileName);
                }

                var target = Path.Combine(contentFolder, fileName);
                images[i].ExtractToFile(target, overwrite: true);
                writtenNames.Add(fileName);

                if (i == 0)
                {
                    coverBytes = File.ReadAllBytes(target);
                }
            }

            // One image per page, full width, in reading order.
            var html = new StringBuilder();
            html.Append("<!DOCTYPE html>\n<html><head><meta charset=\"utf-8\">\n");
            html.Append("<style>body{margin:0;background:#000;text-align:center} ");
            html.Append("img{display:block;width:100%;max-width:900px;margin:0 auto}</style>\n");
            html.Append("</head>\n<body>\n");
            for (var i = 0; i < writtenNames.Count; i++)
            {
                html.Append("<img src=\"")
                    .Append(WebUtility.HtmlEncode(writtenNames[i]))
                    .Append("\" alt=\"Page ").Append(i + 1).Append("\"/>\n");
            }

            html.Append("</body></html>\n");
            File.WriteAllText(
                Path.Combine(contentFolder, "index.html"), html.ToString(),
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            var book = new Book
            {
                Title = Path.GetFileNameWithoutExtension(path),
                Format = "CBZ",
                SourcePath = path,
                ContentFolder = contentFolder,
                StartHref = "index.html",
                Chapters = writtenNames.Select((_, i) => new Chapter
                {
                    Id = (i + 1).ToString(),
                    Title = $"Page {i + 1}",
                    FileName = "index.html",
                }).ToList(),
            };

            // Cover: the first image.
            var firstImage = images[0].Name;
            var coverExtension = Path.GetExtension(firstImage);
            if (coverExtension.Length == 0)
            {
                coverExtension = ".jpg";
            }

            Directory.CreateDirectory(AppData.CoversFolder);
            var storedCover = BookLoader.CoverPathFor(path, coverExtension);
            File.WriteAllBytes(storedCover, coverBytes);
            book.CoverPath = storedCover;
            book.CoverImage = coverBytes;

            return book;
        }
    }
}
