using System.Collections;
using System.Text.RegularExpressions;
using Sitka.Models;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;

namespace Sitka.Dialogs;

public sealed partial class MetadataDialog : ContentDialog
{
    public MetadataDialog(Book book)
    {
        InitializeComponent();

        TitleText.Text = book.Title;
        AuthorsText.Text = AuthorsTextOf(book.Authors);
        PublisherText.Text = string.IsNullOrEmpty(book.Publisher) ? "" : $"Publisher: {book.Publisher}";
        FormatText.Text = $"Format: {book.Format}";
        LanguageText.Text = string.IsNullOrEmpty(book.Language) ? "" : $"Language: {book.Language}";
        SourcePathText.Text = book.SourcePath;
        DescriptionText.Text = string.IsNullOrEmpty(book.Description)
            ? "No description available."
            : PlainTextFromHtml(book.Description);

        if (!string.IsNullOrEmpty(book.CoverPath) && File.Exists(book.CoverPath))
        {
            try { CoverImage.Source = new BitmapImage(new Uri(book.CoverPath)); }
            catch { CoverImage.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed; }
        }
        else
        {
            CoverImage.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
        }
    }

    private static string AuthorsTextOf(object? authors) => authors switch
    {
        null => "",
        string s => s,
        IEnumerable<string> list => string.Join(", ", list),
        IEnumerable e => string.Join(", ", e.Cast<object>()),
        _ => authors.ToString() ?? "",
    };

    // Book descriptions from EPUB metadata are often HTML (e.g. an
    // Amazon review blurb with <div>/<h3>/<p>/<em> tags). A plain
    // TextBlock shows those tags literally, so convert to plain text:
    // keep paragraph/heading breaks as newlines, strip the tags, then
    // decode entities (&amp; &mdash; &hellip; ...).
    private static string PlainTextFromHtml(string html)
    {
        string text = html;
        text = Regex.Replace(text, @"</(p|div|h[1-6]|li|tr|blockquote)>", "\n", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"<br\s*/?>", "\n", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"<[^>]+>", string.Empty);
        text = System.Net.WebUtility.HtmlDecode(text);
        text = Regex.Replace(text, @"[ \t\u00a0]+", " ");
        text = Regex.Replace(text, @"\n[ \t]*\n+", "\n\n");
        return text.Trim();
    }
}
