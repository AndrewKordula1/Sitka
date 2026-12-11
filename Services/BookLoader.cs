// BookLoader.cs — dispatches a book file to the right format parser.
//
// Supported formats: EPUB, MOBI / AZW / AZW3, FB2, CBZ, PDF.
// PDF is not parsed here: the app renders PDFs with pdf.js, so the loader
// only records the file path and a title derived from the file name.
// Plain .NET only — no WinUI / Windows.UI types in this file.

using System.Security.Cryptography;
using System.Text;
using Sitka.Models;

namespace Sitka.Services;

/// <summary>Loads a book file into a <see cref="Book"/> by file extension.</summary>
public static class BookLoader
{
    /// <summary>
    /// Loads the book at <paramref name="path"/>, dispatching on the file
    /// extension (case-insensitive).
    /// </summary>
    /// <exception cref="NotSupportedException">
    /// Thrown when the file extension is not a supported book format.
    /// </exception>
    public static Task<Book> LoadAsync(string path)
    {
        var extension = Path.GetExtension(path).ToLowerInvariant();
        return extension switch
        {
            ".epub" => EpubParser.LoadAsync(path),
            ".mobi" or ".azw" or ".azw3" => MobiParser.LoadAsync(path),
            ".fb2" => Fb2Parser.LoadAsync(path),
            ".cbz" => CbzParser.LoadAsync(path),
            ".cbr" => CbrParser.LoadAsync(path),
            ".pdf" => Task.FromResult(LoadPdf(path)),
            _ => throw new NotSupportedException(
                $"Unsupported book format '{extension}'. " +
                "Supported formats: EPUB, MOBI, AZW, AZW3, FB2, CBZ, CBR, PDF."),
        };
    }

    /// <summary>
    /// The per-book working folder under <see cref="AppData.TempFolder"/>.
    /// The folder name is the first 16 hex characters of the SHA-256 hash of
    /// the book's absolute path, so the same book always maps to the same
    /// folder and different books never collide.
    /// </summary>
    public static string TempFolderFor(string path)
    {
        return Path.Combine(AppData.TempFolder, HashOfPath(path));
    }

    /// <summary>
    /// The path of the stored cover image for the book at
    /// <paramref name="path"/>: <see cref="AppData.CoversFolder"/> plus the
    /// SHA-256 hash of the absolute path plus <paramref name="extension"/>
    /// (a leading dot is added when missing).
    /// </summary>
    public static string CoverPathFor(string path, string extension)
    {
        if (string.IsNullOrEmpty(extension))
        {
            extension = ".jpg";
        }
        else if (!extension.StartsWith('.'))
        {
            extension = "." + extension;
        }

        return Path.Combine(
            AppData.CoversFolder, HashOfPath(path) + extension.ToLowerInvariant());
    }

    /// <summary>SHA-256 of the absolute path, first 16 hex characters.</summary>
    internal static string HashOfPath(string path)
    {
        var absolute = Path.GetFullPath(path);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(absolute));
        return Convert.ToHexString(hash).ToLowerInvariant()[..16];
    }

    /// <summary>
    /// Builds the <see cref="Book"/> for a PDF. The PDF itself is rendered
    /// by pdf.js in the app, so no content is extracted here; the title is
    /// the file name without its extension.
    /// </summary>
    private static Book LoadPdf(string path)
    {
        return new Book
        {
            Title = Path.GetFileNameWithoutExtension(path),
            Format = "PDF",
            SourcePath = path,
            PdfPath = path,
            ContentFolder = null,
        };
    }
}
