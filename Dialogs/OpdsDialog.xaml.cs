using System.Collections;
using System.Collections.ObjectModel;
using Sitka.Models;
using Sitka.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Sitka.Dialogs;

public sealed partial class OpdsDialog : ContentDialog
{
    private readonly ObservableCollection<OpdsResultItem> _results = new();

    /// <summary>The URL the current results came from. While the URL
    /// box still shows it, Fetch follows a selected sub-catalog
    /// instead of refetching the same feed.</summary>
    private string _resultsUrl = "";

    /// <summary>Raised after a downloaded book has been added to the library,
    /// so the caller can refresh its library view.</summary>
    public event EventHandler? BookAdded;

    public OpdsDialog()
    {
        InitializeComponent();
        ResultsListView.ItemsSource = _results;
        ResultsListView.SelectionChanged += (s, e) => UpdateDownloadButton();
    }

    /// <summary>Download is for books only: a sub-catalog entry is
    /// browsed into with Fetch, not downloaded.</summary>
    private void UpdateDownloadButton() =>
        DownloadButton.IsEnabled = ResultsListView.SelectedItem is OpdsResultItem item
            && !item.IsCatalog;

    private async void FetchButton_Click(object sender, RoutedEventArgs e)
    {
        string url = CatalogUrlTextBox.Text.Trim();

        // Follow a selected sub-catalog when the URL box still shows
        // the catalog these results came from (the user hasn't typed a
        // different one): Fetch then means "open this section", and
        // the box is updated to the followed URL so it stays truthful.
        if (ResultsListView.SelectedItem is OpdsResultItem selected && selected.IsCatalog
            && string.Equals(url, _resultsUrl, StringComparison.OrdinalIgnoreCase))
        {
            url = selected.Entry.CatalogUrl!;
            CatalogUrlTextBox.Text = url;
        }

        if (string.IsNullOrEmpty(url))
        {
            StatusText.Text = "Enter a catalog URL first.";
            return;
        }

        FetchButton.IsEnabled = false;
        DownloadButton.IsEnabled = false;
        StatusText.Text = "Fetching catalog…";
        _results.Clear();

        try
        {
            var entries = await OpdsService.FetchCatalogAsync(url);
            _resultsUrl = url;
            foreach (var entry in entries)
                _results.Add(new OpdsResultItem(entry));
            int catalogs = _results.Count(item => item.IsCatalog);
            StatusText.Text = _results.Count == 0
                ? "The catalog returned no books."
                : catalogs > 0
                    ? $"{_results.Count} item(s) found, {catalogs} of them catalog(s). Select a book to download it, or a catalog and press Fetch to open it."
                    : $"{_results.Count} book(s) found. Select one and download it.";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Couldn't fetch that catalog: {ex.Message}";
        }
        finally
        {
            FetchButton.IsEnabled = true;
        }
    }

    private async void DownloadButton_Click(object sender, RoutedEventArgs e)
    {
        if (ResultsListView.SelectedItem is not OpdsResultItem item)
            return;

        DownloadButton.IsEnabled = false;
        StatusText.Text = $"Downloading “{item.Title}”…";

        try
        {
            // Downloads go into the configured library folder; if none is
            // set, the app data folder is used instead.
            string libraryFolder = SettingsService.Load().LibraryFolder;
            if (string.IsNullOrWhiteSpace(libraryFolder))
                libraryFolder = AppData.Folder;
            Directory.CreateDirectory(libraryFolder);

            string savedPath = await OpdsService.DownloadAsync(item.Entry, libraryFolder);
            var book = await BookLoader.LoadAsync(savedPath);
            LibraryService.AddOrUpdate(book);

            StatusText.Text = $"Downloaded and added “{book.Title}”.";
            BookAdded?.Invoke(this, EventArgs.Empty);
        }
        catch (NotSupportedException ex)
        {
            StatusText.Text = $"Downloaded, but the file couldn't be opened: {ex.Message}";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Download failed: {ex.Message}";
        }
        finally
        {
            UpdateDownloadButton();
        }
    }
}

/// <summary>One OPDS catalog entry as shown in the results list.</summary>
public sealed class OpdsResultItem
{
    public OpdsEntry Entry { get; }
    public string Title => Entry.Title;
    public string AuthorsText => AuthorsTextOf(Entry.Authors);
    public string Summary => Entry.Summary ?? "";

    /// <summary>True when this entry is a sub-catalog to browse into,
    /// not a book: it has a catalog link and no acquisition link.</summary>
    public bool IsCatalog => Entry.CatalogUrl != null && Entry.AcquisitionUrl == null;

    /// <summary>Marker line shown under a sub-catalog entry
    /// (empty for books).</summary>
    public string TypeText => IsCatalog
        ? "Catalog — select it and press Fetch to open it."
        : "";

    /// <summary>Whether the marker line takes up space at all.</summary>
    public Visibility TypeVisibility => IsCatalog
        ? Visibility.Visible
        : Visibility.Collapsed;

    public OpdsResultItem(OpdsEntry entry) => Entry = entry;

    private static string AuthorsTextOf(object? authors) => authors switch
    {
        null => "",
        string s => s,
        IEnumerable<string> list => string.Join(", ", list),
        IEnumerable e => string.Join(", ", e.Cast<object>()),
        _ => authors.ToString() ?? "",
    };
}
