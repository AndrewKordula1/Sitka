// CbrParser.cs — reads CBR (Comic Book RAR) files via SharpCompress.
//
// A CBR is a RAR of images. The images are extracted in reading order
// into a per-book folder, and a generated index.html shows them one per
// page — the same shape as CBZ (see CbzParser), only the container
// differs. Plain .NET only — no WinUI / Windows.UI types in this file.

using System.Net;
using System.Text;

using SharpCompress.Archives;

using Sitka.Models;

namespace Sitka.Services;

/// <summary>Parses a CBR file (a RAR of images) into a <see cref="Book"/>.</summary>
public static class CbrParser
{
    private static readonly string[] ImageExtensions =
    {
        ".jpg", ".jpeg", ".png", ".gif", ".webp", ".bmp",
    };

    /// <summary>Loads the CBR at <paramref name="path"/> into a <see cref="Book"/>.</summary>
    /// <exception cref="IOException">
    /// Thrown when the file is not a RAR archive or contains no images.
    /// </exception>
    public static Task<Book> LoadAsync(string path)
    {
        return Task.Run(() => Load(path));
    }

    private static Book Load(string path)
    {
        IArchive archive;
        try
        {
            archive = ArchiveFactory.Open(path);
        }
        catch (Exception ex) when (ex is InvalidOperationException or SharpCompress.Common.SharpCompressException)
        {
            throw new IOException($"The file '{path}' is not a valid CBR (not a RAR archive).", ex);
        }

        using (archive)
        {
            // Image entries only, in natural reading order (page9 before
            // page10): numeric runs compare numerically.
            var images = archive.Entries
                .Where(e => !e.IsDirectory
                    && !string.IsNullOrEmpty(e.Key)
                    && ImageExtensions.Contains(
                        Path.GetExtension(e.Key), StringComparer.OrdinalIgnoreCase))
                .OrderBy(e => e.Key ?? "", new NaturalComparer())
                .ToList();

            if (images.Count == 0)
            {
                throw new IOException($"The CBR file '{path}' contains no images.");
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
                var fileName = Path.GetFileName(images[i].Key) ?? "";
                if (fileName.Length == 0)
                {
                    continue;
                }

                if (!usedNames.Add(fileName))
                {
                    fileName = $"{i + 1:D4}-{fileName}";
                    usedNames.Add(fileName);
                }

                var target = Path.Combine(contentFolder, fileName);
                using (var stream = images[i].OpenEntryStream())
                using (var file = File.Create(target))
                {
                    stream.CopyTo(file);
                }

                writtenNames.Add(fileName);

                if (coverBytes.Length == 0)
                {
                    coverBytes = File.ReadAllBytes(target);
                }
            }

            if (writtenNames.Count == 0)
            {
                throw new IOException($"The CBR file '{path}' contains no images.");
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
                Format = "CBR",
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
            var firstImage = writtenNames[0];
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
