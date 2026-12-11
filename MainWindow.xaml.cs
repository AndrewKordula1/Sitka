using System.Collections;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Sitka.Dialogs;
using Sitka.Models;
using Sitka.Services;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Web.WebView2.Core;
using Windows.Graphics;
using Windows.Storage.Pickers;
using Windows.System;
using WinRT.Interop;

namespace Sitka;

public sealed partial class MainWindow : Window
{
    private ReaderSettings _settings = new();
    private List<LibraryEntry> _library = new();
    private readonly ObservableCollection<LibraryItem> _libraryItems = new();
    private readonly ObservableCollection<TocItem> _tocItems = new();
    private readonly ObservableCollection<BookmarkListItem> _bookmarkItems = new();

    private Book? _currentBook;
    private LibraryEntry? _currentEntry;
    private string? _currentTempFolder;
    private bool _isPdf;
    private bool _sliderDragging;
    private bool _isUpdatingProgress; // true while UpdateProgressDisplay sets the slider value programmatically
    private DateTime _lastSeekAt = DateTime.MinValue; // throttles live seeks while dragging the progress slider
    private bool _applyingSettings; // guards control events while settings are being applied to the UI
    private bool _settingsReady; // false until startup has loaded + applied the saved settings; SaveSettings is a no-op while false

    // Fullscreen reading: SetFullscreen stores the pre-fullscreen state
    // so toggling off (button or Esc) restores it exactly.
    private bool _isFullscreen;
    private AppWindowPresenterKind _previousPresenterKind = AppWindowPresenterKind.Default;
    private GridLength _previousTocWidth = new GridLength(260, GridUnitType.Pixel);
    private GridLength _previousTitleBarHeight = new GridLength(32, GridUnitType.Pixel);

    // The WebView2 is created on demand, not declared in XAML (see
    // GetReaderWebViewAsync). Null until the first book is opened.
    private WebView2? _readerWebView;
    private bool _webViewEventsWired;

    // Last state reported by the reader page.
    private string _lastCfi = "";
    private double _lastProgress;
    private string _lastChapterTitle = "";
    private string _lastSelectionText = "";
    private string _lastSelectionCfi = "";
    // Reading-time estimate (words reported by the reader page; 0 / -1
    // means "not counted yet"). Reset when a book is opened.
    private int _totalWords;
    private int _chapterWordsLeft = -1;

    // True from the start of a book open until OnReaderReadyAsync has
    // sent the saved-location restore. While true, location reports
    // still update the display, but their progress is NOT saved: the
    // page's first report is its start position, and persisting it
    // would overwrite the book's stored position before the restore
    // lands. Cleared on every exit from the open sequence (ready,
    // reader error, close) so saving can never get stuck off.
    private bool _awaitingRestore;

    private bool _ttsPending; // chapterText was requested for TTS
    private readonly TtsService _tts = new();

    public MainWindow()
    {
        StartupLog.Write("MainWindow ctor: start");
        // Load the saved settings BEFORE InitializeComponent creates
        // the controls. The font-size slider is coerced to its minimum
        // (12) while the window is being built, and its ValueChanged
        // handler fires during construction; against a default settings
        // object it saved those defaults over the user's file, so every
        // setting reverted on restart (the saved file came back with
        // FontSize exactly 12). Loading here — the one load point —
        // means construction-time events can only ever touch the real
        // settings, and SaveSettings stays gated until they are applied.
        try { _settings = SettingsService.Load(); }
        catch { _settings = new ReaderSettings(); }
        InitializeComponent();
        StartupLog.Write("MainWindow ctor: InitializeComponent done");
        Title = "Sitka";

#if !DEBUG
        // ReaderStatusText doubles as the reader page's debug readout
        // (raw section file names, reader error strings), so it is
        // only displayed in Debug builds. The find-result count that
        // shares its row is a real feature and stays in every build.
        ReaderStatusText.Visibility = Visibility.Collapsed;
#endif

        // Modern WinUI title bar (Mica) instead of the Win32 one.
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        SystemBackdrop = new Microsoft.UI.Xaml.Media.MicaBackdrop();
        StartupLog.Write("MainWindow ctor: title bar + Mica set");
        ApplyTitleBarColors();
        StartupLog.Write("MainWindow ctor: ApplyTitleBarColors done");

        // Re-apply the caption-button colours if the system theme changes.
        RootGrid.ActualThemeChanged += (s, e) => ApplyTitleBarColors();

        // Default size + window icon (taskbar + title bar).
        var hwnd = WindowNative.GetWindowHandle(this);
        var windowId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hwnd);
        var appWindow = AppWindow.GetFromWindowId(windowId);
        appWindow.Resize(new SizeInt32(1000, 700));
        StartupLog.Write("MainWindow ctor: Resize done");
        appWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "sitka.ico"));
        StartupLog.Write("MainWindow ctor: SetIcon done");

        // Window has no Loaded event in WinUI 3, so start the first load
        // right here. InitializeComponent has already created the controls.
        Initialize();
        StartupLog.Write("MainWindow ctor: Initialize done");
        StartupLog.Write("MainWindow ctor: end");
    }

    // Creates the WebView2 on first use, when a book is opened, and
    // initializes it. It is NOT in the XAML: the startup log showed the
    // app crashing after Activate() returned but before the WebView2's
    // Loaded event ever fired — a WebView2 in the tree at startup crashes
    // natively (CoreMessagingXP.dll, 0xc000027b) during the first layout.
    // Creating it only once the window is up and a book is being opened
    // keeps it out of the startup path entirely.
    private async Task<WebView2> GetReaderWebViewAsync()
    {
        if (_readerWebView != null && _readerWebView.CoreWebView2 != null)
            return _readerWebView;
        WebView2 webView = _readerWebView ?? new WebView2();
        if (_readerWebView == null)
        {
            StartupLog.Write("GetReaderWebViewAsync: creating WebView2");
            _readerWebView = webView;
            ReaderWebViewHost.Children.Add(webView);
        }
        StartupLog.Write("GetReaderWebViewAsync: calling EnsureCoreWebView2Async");
        await webView.EnsureCoreWebView2Async();
        StartupLog.Write("GetReaderWebViewAsync: EnsureCoreWebView2Async done");
        if (!_webViewEventsWired && webView.CoreWebView2 != null)
        {
            webView.CoreWebView2.WebMessageReceived += CoreWebView2_WebMessageReceived;
            webView.CoreWebView2.NavigationCompleted += CoreWebView2_NavigationCompleted;
            _webViewEventsWired = true;
            StartupLog.Write("GetReaderWebViewAsync: events wired");
        }
        return webView;
    }

    private void Initialize()
    {
        StartupLog.Write("Initialize: start");
        try
        {
            AppData.EnsureFolders();
        }
        catch (Exception ex)
        {
            LibraryStatusText.Text = $"Couldn't create the app data folder: {ex.Message}";
        }

        // Settings were already loaded in the constructor, before
        // InitializeComponent — see there for why the order matters.

        try { _library = LibraryService.Load(); }
        catch { _library = new List<LibraryEntry>(); }

        BooksGridView.ItemsSource = _libraryItems;
        TocListView.ItemsSource = _tocItems;
        BookmarksListView.ItemsSource = _bookmarkItems;

        PopulateFontFamilyComboBox();
        ApplySettingsToControls();
        // Startup has loaded and applied the saved settings: from here
        // on, control events are the user's and may be saved.
        _settingsReady = true;
        // Initialize is synchronous (called from the ctor), so the scan
        // runs fire-and-forget: it refreshes the library view itself
        // when it finishes, and the books already in the library show
        // immediately.
        _ = ScanLibraryFolderAsync();
        RefreshLibraryView();
        ShowLibraryView();
        StartupLog.Write("Initialize: end");

        // The WebView2 is created by GetReaderWebViewAsync when the first
        // book is opened — it is not in the XAML at all.
    }

    // ---- Title bar ----

    // The caption buttons (minimise/maximise/close) fall back to the system
    // theme for their hover/pressed colours, which is why the minimise
    // button went black on hover while the app is Light. Set every button
    // colour explicitly from the theme so the title bar matches the rest
    // of the UI in both themes. (Copied from the Weather app.)
    private void ApplyTitleBarColors()
    {
        bool dark = IsSystemInDarkMode();
        var titleBar = AppWindow.TitleBar;
        if (dark)
        {
            titleBar.ButtonBackgroundColor = Microsoft.UI.Colors.Transparent;
            titleBar.ButtonInactiveBackgroundColor = Microsoft.UI.Colors.Transparent;
            titleBar.ButtonHoverBackgroundColor = Windows.UI.Color.FromArgb(0xFF, 0x3A, 0x3A, 0x3A);
            titleBar.ButtonPressedBackgroundColor = Windows.UI.Color.FromArgb(0xFF, 0x2C, 0x2C, 0x2C);
            titleBar.ButtonForegroundColor = Microsoft.UI.Colors.White;
            titleBar.ButtonInactiveForegroundColor = Windows.UI.Color.FromArgb(0xFF, 0x80, 0x80, 0x80);
            titleBar.ButtonHoverForegroundColor = Microsoft.UI.Colors.White;
            titleBar.ButtonPressedForegroundColor = Microsoft.UI.Colors.White;
        }
        else
        {
            titleBar.ButtonBackgroundColor = Microsoft.UI.Colors.Transparent;
            titleBar.ButtonInactiveBackgroundColor = Microsoft.UI.Colors.Transparent;
            titleBar.ButtonHoverBackgroundColor = Windows.UI.Color.FromArgb(0xFF, 0xE5, 0xE5, 0xE5);
            titleBar.ButtonPressedBackgroundColor = Windows.UI.Color.FromArgb(0xFF, 0xD0, 0xD0, 0xD0);
            titleBar.ButtonForegroundColor = Microsoft.UI.Colors.Black;
            titleBar.ButtonInactiveForegroundColor = Windows.UI.Color.FromArgb(0xFF, 0x80, 0x80, 0x80);
            titleBar.ButtonHoverForegroundColor = Microsoft.UI.Colors.Black;
            titleBar.ButtonPressedForegroundColor = Microsoft.UI.Colors.Black;
        }
    }

    private static bool IsSystemInDarkMode()
    {
        var uiSettings = new Windows.UI.ViewManagement.UISettings();
        var background = uiSettings.GetColorValue(Windows.UI.ViewManagement.UIColorType.Background);
        return background.R < 128;
    }

    // ---- Views ----

    private void ShowLibraryView()
    {
        LibraryView.Visibility = Visibility.Visible;
        ReaderView.Visibility = Visibility.Collapsed;
    }

    private void ShowReaderView()
    {
        LibraryView.Visibility = Visibility.Collapsed;
        ReaderView.Visibility = Visibility.Visible;
    }

    // ---- Fullscreen reading ----

    private void FullscreenToggleButton_Click(object sender, RoutedEventArgs e)
    {
        // A ToggleButton flips IsChecked before Click runs, so it already
        // holds the state the user asked for.
        SetFullscreen(FullscreenToggleButton.IsChecked == true);
    }

    private void ExitFullscreenButton_Click(object sender, RoutedEventArgs e)
    {
        SetFullscreen(false);
    }

    private void SetFullscreen(bool fullscreen)
    {
        if (fullscreen == _isFullscreen)
            return;
        var hwnd = WindowNative.GetWindowHandle(this);
        var windowId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hwnd);
        var appWindow = AppWindow.GetFromWindowId(windowId);
        if (appWindow == null)
            return;
        if (fullscreen)
        {
            // Remember the exact pre-fullscreen state so exiting
            // restores it (presenter, TOC width, title-bar height).
            _previousPresenterKind = appWindow.Presenter.Kind;
            _previousTocWidth = TocColumn.Width;
            _previousTitleBarHeight = TitleBarRow.Height;
            appWindow.SetPresenter(AppWindowPresenterKind.FullScreen);
            // Hide every piece of chrome so only the book shows. The
            // toolbar, progress, and status rows are Auto height and the
            // WebView host row is *, so collapsing them grows the book
            // area to fill the window; the TOC column is set to 0 width
            // for the same reason (hiding the pane alone would leave a
            // 260px gap). The title-bar row is fixed 32px, so its height
            // is set to 0 as well.
            TitleBarRow.Height = new GridLength(0);
            AppTitleBar.Visibility = Visibility.Collapsed;
            ReaderToolbarRow1.Visibility = Visibility.Collapsed;
            ReaderToolbarRow2.Visibility = Visibility.Collapsed;
            ProgressSlider.Visibility = Visibility.Collapsed;
            ReaderStatusBar.Visibility = Visibility.Collapsed;
            TocPane.Visibility = Visibility.Collapsed;
            TocColumn.Width = new GridLength(0, GridUnitType.Pixel);
            // The toolbar's fullscreen toggle is hidden with the chrome,
            // so show the floating exit button — the clickable way out.
            ExitFullscreenButton.Visibility = Visibility.Visible;
        }
        else
        {
            appWindow.SetPresenter(_previousPresenterKind);
            TitleBarRow.Height = _previousTitleBarHeight;
            AppTitleBar.Visibility = Visibility.Visible;
            ReaderToolbarRow1.Visibility = Visibility.Visible;
            ReaderToolbarRow2.Visibility = Visibility.Visible;
            ProgressSlider.Visibility = Visibility.Visible;
            ReaderStatusBar.Visibility = Visibility.Visible;
            TocPane.Visibility = Visibility.Visible;
            TocColumn.Width = _previousTocWidth;
            ExitFullscreenButton.Visibility = Visibility.Collapsed;
        }
        _isFullscreen = fullscreen;
        // Show the state on the button: checked look + the "back to
        // window" glyph while fullscreen, expand glyph otherwise.
        FullscreenToggleButton.IsChecked = fullscreen;
        FullscreenButtonIcon.Glyph = fullscreen ? "\uE73F" : "\uE740";
        ToolTipService.SetToolTip(FullscreenToggleButton,
            fullscreen ? "Exit fullscreen (Esc)" : "Fullscreen reading (Esc to exit)");
    }

    // ---- Library ----

    private void RefreshLibraryView()
    {
        // May be called from SelectionChanged while InitializeComponent is
        // still creating the controls; bail out until they all exist.
        if (LibrarySearchBox == null || SortComboBox == null ||
            LibraryEmptyState == null || RemoveBookButton == null ||
            BooksGridView == null)
            return;

        string query = LibrarySearchBox.Text.Trim().ToLowerInvariant();
        string sort = (SortComboBox.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "Title";

        IEnumerable<LibraryEntry> entries = _library;
        if (query.Length > 0)
        {
            entries = entries.Where(e =>
                (e.Title ?? "").ToLowerInvariant().Contains(query) ||
                AuthorsText(e.Authors).ToLowerInvariant().Contains(query));
        }

        entries = sort switch
        {
            "Author" => entries.OrderBy(e => AuthorsText(e.Authors)).ThenBy(e => e.Title),
            "Recently opened" => entries.OrderByDescending(e => e.LastOpened),
            "Progress" => entries.OrderByDescending(e => e.Progress),
            _ => entries.OrderBy(e => e.Title),
        };

        _libraryItems.Clear();
        foreach (var entry in entries)
            _libraryItems.Add(new LibraryItem(entry));

        LibraryEmptyState.Visibility = _libraryItems.Count == 0 && query.Length == 0
            ? Visibility.Visible : Visibility.Collapsed;
        RemoveBookButton.IsEnabled = BooksGridView.SelectedItem is LibraryItem;
    }

    /// <summary>Authors may be a List&lt;string&gt; or a plain string depending on the model; join either way.</summary>
    private static string AuthorsText(object? authors) => authors switch
    {
        null => "",
        string s => s,
        IEnumerable<string> list => string.Join(", ", list),
        IEnumerable e => string.Join(", ", e.Cast<object>()),
        _ => authors.ToString() ?? "",
    };

    /// <summary>
    /// Scans the configured library folder — including subfolders, so books
    /// in their own folder are found — for book files and adds any that
    /// are not already in the library. Runs on startup and when the library
    /// folder changes in Settings. A file that fails to load is skipped, not
    /// fatal. Returns the number of books added.
    /// </summary>
    private async Task<int> ScanLibraryFolderAsync()
    {
        string folder = _settings.LibraryFolder?.Trim() ?? "";
        if (folder.Length == 0 || !Directory.Exists(folder))
            return 0;

        LibraryStatusText.Text = "Scanning library folder…";
        var extensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { ".epub", ".mobi", ".azw", ".azw3", ".fb2", ".cbz", ".cbr", ".pdf" };
        List<string> files;
        try
        {
            files = Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
                .Where(f => extensions.Contains(Path.GetExtension(f)))
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LibraryStatusText.Text = $"Couldn't scan the library folder: {ex.Message}";
            return 0;
        }

        int added = 0;
        foreach (string file in files)
        {
            if (_library.Any(e => string.Equals(e.BookPath, file, StringComparison.OrdinalIgnoreCase)))
                continue;
            try
            {
                var book = await BookLoader.LoadAsync(file);
                LibraryService.AddOrUpdate(book);
                added++;
            }
            catch
            {
                // A single unreadable file must not stop the scan.
            }
        }

        if (added > 0)
        {
            _library = LibraryService.Load();
            RefreshLibraryView();
            LibraryStatusText.Text = $"Added {added} book{(added == 1 ? "" : "s")} from the library folder.";
        }
        else
        {
            LibraryStatusText.Text = "";
        }
        return added;
    }

    private async void AddBookButton_Click(object sender, RoutedEventArgs e) => await AddBookAsync();

    private async Task AddBookAsync()
    {
        var picker = new FileOpenPicker();
        picker.FileTypeFilter.Add(".epub");
        picker.FileTypeFilter.Add(".mobi");
        picker.FileTypeFilter.Add(".azw");
        picker.FileTypeFilter.Add(".azw3");
        picker.FileTypeFilter.Add(".fb2");
        picker.FileTypeFilter.Add(".cbz");
        picker.FileTypeFilter.Add(".cbr");
        picker.FileTypeFilter.Add(".pdf");
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));

        var file = await picker.PickSingleFileAsync();
        if (file == null)
            return;

        await AddBookFromPathAsync(file.Path);
    }

    private async Task AddBookFromPathAsync(string path)
    {
        LibraryStatusText.Text = $"Opening {Path.GetFileName(path)}…";
        try
        {
            var book = await BookLoader.LoadAsync(path);
            LibraryService.AddOrUpdate(book);
            _library = LibraryService.Load();
            RefreshLibraryView();
            LibraryStatusText.Text = $"Added “{book.Title}”.";
        }
        catch (NotSupportedException ex)
        {
            LibraryStatusText.Text = $"Couldn't open that book: {ex.Message}";
        }
        catch (Exception ex)
        {
            LibraryStatusText.Text = $"Couldn't open that book: {ex.Message}";
        }
    }

    private void RemoveBookButton_Click(object sender, RoutedEventArgs e) => RemoveSelectedBook();

    private void RemoveSelectedBook()
    {
        if (BooksGridView.SelectedItem is not LibraryItem item)
            return;
        // Removes the library entry only; the file on disk is kept.
        _library.RemoveAll(e => e.BookPath == item.Entry.BookPath);
        LibraryService.Save(_library);
        RefreshLibraryView();
        LibraryStatusText.Text = $"Removed “{item.Title}” from the library.";
    }

    private void BooksGridView_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        RemoveBookButton.IsEnabled = BooksGridView.SelectedItem is LibraryItem;
    }

    private async void BooksGridView_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is LibraryItem item)
            await OpenBookAsync(item.Entry);
    }

    private void BooksGridView_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        // Select the item under the pointer, then offer Remove on a flyout.
        if ((e.OriginalSource as FrameworkElement)?.DataContext is LibraryItem item)
        {
            BooksGridView.SelectedItem = item;
            var flyout = new MenuFlyout();
            var remove = new MenuFlyoutItem { Text = "Remove from library" };
            remove.Click += (s, args) => RemoveSelectedBook();
            flyout.Items.Add(remove);
            flyout.ShowAt(BooksGridView, e.GetPosition(BooksGridView));
        }
    }

    private void LibrarySearchBox_TextChanged(object sender, TextChangedEventArgs e) => RefreshLibraryView();

    private void SortComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e) => RefreshLibraryView();

    // ---- Opening a book ----

    private async Task OpenBookAsync(LibraryEntry entry)
    {
        ReaderStatusText.Text = $"Opening {entry.Title}…";
        try
        {
            var book = await BookLoader.LoadAsync(entry.BookPath);
            await OpenBookAsync(book, entry);
        }
        catch (NotSupportedException ex)
        {
            LibraryStatusText.Text = $"Couldn't open that book: {ex.Message}";
        }
        catch (Exception ex)
        {
            LibraryStatusText.Text = $"Couldn't open that book: {ex.Message}";
        }
    }

    private async Task OpenBookAsync(Book book, LibraryEntry entry)
    {
        CloseCurrentBook(saveProgress: true);

        _currentBook = book;
        _currentEntry = entry;
        _lastCfi = entry.LastLocation ?? "";
        _lastProgress = entry.Progress;
        _lastChapterTitle = "";
        _lastSelectionText = "";
        _lastSelectionCfi = "";
        _totalWords = 0;
        _chapterWordsLeft = -1;
        // Until OnReaderReadyAsync has sent this book's restore, the
        // page's location reports are not saved (see _awaitingRestore).
        _awaitingRestore = true;
        _isPdf = string.Equals(book.Format, "PDF", StringComparison.OrdinalIgnoreCase);

        ReaderTitleText.Text = book.Title;
        BuildToc(book);
        await LoadBookmarksListAsync();
        UpdateProgressDisplay(entry.Progress, "");
        ApplySettingsToControls();

        // Build the per-book temp folder: web/ is a copy of the reader page
        // and its libraries; book/ is the extracted book content (or the PDF).
        string tempFolder;
        try
        {
            tempFolder = BuildTempFolder(book);
        }
        catch (Exception ex)
        {
            ReaderStatusText.Text = $"Couldn't prepare that book: {ex.Message}";
            _currentBook = null;
            _currentEntry = null;
            _awaitingRestore = false;
            return;
        }
        _currentTempFolder = tempFolder;

        ShowReaderView();

        WebView2 webView;
        try
        {
            webView = await GetReaderWebViewAsync();
        }
        catch (Exception ex)
        {
            StartupLog.Write($"OpenBook: WebView2 failed: {ex.GetType().Name}: {ex.Message}");
            ReaderStatusText.Text = $"WebView2 couldn't start: {ex.Message}";
            _awaitingRestore = false;
            return;
        }

        // One virtual hostname maps to the temp folder, so the reader page
        // and the book content share an origin (https://reader.local/).
        webView.CoreWebView2.SetVirtualHostNameToFolderMapping(
            "reader.local", tempFolder, CoreWebView2HostResourceAccessKind.Allow);

        if (_isPdf)
        {
            // The PDF page takes the file in its query string.
            webView.CoreWebView2.Navigate(
                "https://reader.local/web/pdf.html?file=/book/book.pdf");
        }
        else
        {
            webView.CoreWebView2.Navigate(
                "https://reader.local/web/reader.html");
        }
        // The "ready" message from the page triggers the open + settings
        // + restore-location sequence (see CoreWebView2_WebMessageReceived).
    }

    private static string BuildTempFolder(Book book)
    {
        AppData.EnsureFolders();
        string tempFolder = Path.Combine(AppData.TempFolder, "book-" + Guid.NewGuid().ToString("N"));
        string webFolder = Path.Combine(tempFolder, "web");
        string bookFolder = Path.Combine(tempFolder, "book");
        Directory.CreateDirectory(webFolder);
        Directory.CreateDirectory(bookFolder);

        // Copy every file in Assets/web/ (reader.html, reader.js, reader.css,
        // pdf.html, pdf.js, epub.min.js, jszip.min.js, pdf.min.mjs, ...).
        string assetsWeb = Path.Combine(AppContext.BaseDirectory, "Assets", "web");
        foreach (string file in Directory.EnumerateFiles(assetsWeb, "*", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(assetsWeb, file);
            string dest = Path.Combine(webFolder, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.Copy(file, dest, overwrite: true);
        }

        if (string.Equals(book.Format, "PDF", StringComparison.OrdinalIgnoreCase))
        {
            string pdfSource = book.PdfPath ?? book.SourcePath;
            if (string.IsNullOrEmpty(pdfSource) || !File.Exists(pdfSource))
                throw new FileNotFoundException("The PDF file could not be found.", pdfSource);
            File.Copy(pdfSource, Path.Combine(bookFolder, "book.pdf"), overwrite: true);
        }
        else
        {
            if (string.IsNullOrEmpty(book.ContentFolder) || !Directory.Exists(book.ContentFolder))
                throw new DirectoryNotFoundException("The extracted book content could not be found.");
            foreach (string file in Directory.EnumerateFiles(book.ContentFolder, "*", SearchOption.AllDirectories))
            {
                string relative = Path.GetRelativePath(book.ContentFolder, file);
                string dest = Path.Combine(bookFolder, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                File.Copy(file, dest, overwrite: true);
            }
        }

        return tempFolder;
    }

    private void CloseCurrentBook(bool saveProgress)
    {
        // Closing a book ends any pending open: never leave progress
        // saving suppressed for whatever happens next.
        _awaitingRestore = false;
        if (_currentBook == null)
            return;
        try { _tts.Stop(); } catch { /* TTS must never crash the app. */ }
        if (saveProgress && _currentEntry != null)
        {
            try
            {
                LibraryService.UpdateProgress(_currentEntry.BookPath, _lastProgress,
                    string.IsNullOrEmpty(_lastCfi) ? null : _lastCfi);
            }
            catch { /* Saving progress is best-effort on close. */ }
        }
        if (_currentTempFolder != null)
        {
            try { Directory.Delete(_currentTempFolder, recursive: true); } catch { /* Best effort. */ }
            _currentTempFolder = null;
        }
        _currentBook = null;
        _currentEntry = null;
    }

    private void BackToLibraryButton_Click(object sender, RoutedEventArgs e)
    {
        CloseCurrentBook(saveProgress: true);
        _library = LibraryService.Load();
        RefreshLibraryView();
        ShowLibraryView();
    }

    // ---- Table of contents ----

    private void BuildToc(Book book)
    {
        _tocItems.Clear();
        foreach (var entry in book.TableOfContents)
            AddTocEntry(entry);
    }

    private void AddTocEntry(TocEntry entry)
    {
        _tocItems.Add(new TocItem
        {
            Title = entry.Title,
            Href = entry.Href,
            Indent = new Thickness(entry.Level * 16, 0, 0, 0),
        });
        foreach (var child in entry.Children)
            AddTocEntry(child);
    }

    private async void TocListView_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is TocItem item && !string.IsNullOrEmpty(item.Href))
            await PostToReaderAsync(new { type = "goToChapter", href = item.Href });
    }

    private void TocToggleButton_Click(object sender, RoutedEventArgs e)
    {
        bool hidden = TocColumn.Width.Value == 0;
        TocColumn.Width = new GridLength(hidden ? 260 : 0, GridUnitType.Pixel);
    }

    private void TocCloseButton_Click(object sender, RoutedEventArgs e)
    {
        TocColumn.Width = new GridLength(0, GridUnitType.Pixel);
    }

    // ---- Messaging with the reader page ----

    /// <summary>Send a JSON message to the reader page; silently ignored until the page is ready.</summary>
    private async Task PostToReaderAsync(object message)
    {
        if (_readerWebView?.CoreWebView2 == null)
            return;
        try
        {
            string json = JsonSerializer.Serialize(message);
            await _readerWebView.CoreWebView2.ExecuteScriptAsync(
                $"window.Sitka.handleMessage({json})");
        }
        catch (Exception ex)
        {
            // The page is not ready yet, or navigation is in flight.
            // Log it: a messaging failure used to be swallowed here, which
            // hid a real bug (the page's handler was registered under a
            // different window name than the one this method calls).
            StartupLog.Write($"PostToReaderAsync failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private async void CoreWebView2_WebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        // async void: any exception escaping here becomes a native crash
        // in CoreMessagingXP.dll (0xc000027b) with no managed crash log,
        // so the whole body is guarded. (Same fix as the Notepad's save.)
        try
        {
            string text;
            try { text = e.TryGetWebMessageAsString(); }
            catch { return; }

            JsonDocument doc;
            try { doc = JsonDocument.Parse(text); }
            catch { return; }

            using (doc)
            {
                var root = doc.RootElement;
                if (!root.TryGetProperty("type", out var typeProp))
                    return;
                string type = typeProp.GetString() ?? "";

                switch (type)
                {
                    case "ready":
                        await OnReaderReadyAsync();
                        break;

                    case "location":
                        await OnLocationMessageAsync(root);
                        break;

                    case "selection":
                        OnSelectionMessage(root);
                        break;

                    case "findResult":
                        OnFindResultMessage(root);
                        break;

                    case "chapterText":
                        await OnChapterTextMessageAsync(root);
                        break;

                    case "shortcut":
                        await OnShortcutMessageAsync(root);
                        break;

                    case "highlightClicked":
                        OnHighlightClickedMessage(root);
                        break;

                    case "error":
                        // The open sequence is over, even though the
                        // restore was never sent: don't leave progress
                        // saving stuck off for this book.
                        _awaitingRestore = false;
                        if (root.TryGetProperty("message", out var msg))
                            ReaderStatusText.Text = msg.GetString() ?? "";
                        break;
                }
            }
        }
        catch (Exception ex)
        {
            ReaderStatusText.Text = $"Reader message failed: {ex.Message}";
        }
    }

    private async Task OnReaderReadyAsync()
    {
        if (_currentBook == null)
            return;
        // Open the book in the reader page.
        if (!_isPdf)
        {
            if (string.Equals(_currentBook.Format, "EPUB", StringComparison.OrdinalIgnoreCase))
            {
                string opf = (_currentBook.OpfPath ?? "").Replace('\\', '/');
                await PostToReaderAsync(new
                {
                    type = "openEpub",
                    url = "/book/" + opf,
                    startCfi = "",
                });
            }
            else
            {
                // MOBI / FB2 / CBZ: the loader already converted the book to
                // HTML, and the content folder holds index.html.
                await PostToReaderAsync(new { type = "openHtml", url = "/book/index.html" });
            }
        }
        // For PDF the navigation itself opened the file (pdf.html?file=...),
        // so no open message is needed.

        await SendSettingsToReaderAsync();

        // Restore the saved location, if any.
        if (!string.IsNullOrEmpty(_lastCfi))
            await PostToReaderAsync(new { type = "goTo", cfi = _lastCfi });

        // The restore (or the decision that there is nothing to
        // restore) has been sent: location reports from here on are
        // genuine reading progress and may be saved again.
        _awaitingRestore = false;

        // Re-send the book's saved highlights/notes so they are drawn
        // again: the page's highlight registry starts empty on every
        // load, so without this they exist only in the session that
        // created them (the flyout could still jump to them, but
        // nothing was highlighted there). Same message shape as the
        // two creation paths below.
        if (_currentEntry != null)
        {
            var savedAnnotations = LoadAnnotations();
            foreach (var annotation in savedAnnotations.Annotations)
            {
                await PostToReaderAsync(new
                {
                    type = "addHighlight",
                    id = annotation.Id,
                    cfi = annotation.Location,
                    color = string.IsNullOrEmpty(annotation.Color) ? "yellow" : annotation.Color,
                    note = annotation.Note ?? "",
                });
            }
        }

        ReaderStatusText.Text = _currentBook.Title;
    }

    private async Task SendSettingsToReaderAsync()
    {
        await PostToReaderAsync(new { type = "setTheme", theme = _settings.Theme });
        await PostToReaderAsync(new
        {
            type = "setFont",
            family = _settings.FontFamily,
            size = _settings.FontSize,
            lineHeight = _settings.LineSpacing,
            margin = _settings.Margin,
            align = _settings.TextAlign,
        });
        await PostToReaderAsync(new { type = "setLayout", layout = _settings.Layout });
        await PostToReaderAsync(new { type = "setHyphenation", enabled = _settings.Hyphenation });
    }

    private async Task OnLocationMessageAsync(JsonElement root)
    {
        string cfi = root.TryGetProperty("cfi", out var cfiProp) ? cfiProp.GetString() ?? "" : "";
        double progress = root.TryGetProperty("progress", out var p) && p.TryGetDouble(out double d) ? d : _lastProgress;
        string chapterTitle = root.TryGetProperty("chapterTitle", out var ct) ? ct.GetString() ?? "" : "";
        string chapterHref = root.TryGetProperty("chapterHref", out var ch) ? ch.GetString() ?? "" : "";
        _ = chapterHref; // kept for a future chapter-aware progress display
        // Reading-time estimate (250 words/min). totalWords is 0 until the
        // page has counted the book; chapterWordsLeft is -1 when unknown.
        // A message that omits them (e.g. PDF) leaves the last values.
        if (root.TryGetProperty("totalWords", out var tw) && tw.TryGetInt32(out int totalWords))
            _totalWords = totalWords;
        if (root.TryGetProperty("chapterWordsLeft", out var cw) && cw.TryGetInt32(out int chapterWordsLeft))
            _chapterWordsLeft = chapterWordsLeft;

        _lastCfi = cfi;
        _lastProgress = progress;
        StartupLog.Write($"Location reported: progress={progress:F3} chapter='{chapterTitle}' cfi='{cfi}'");
        if (!string.IsNullOrEmpty(chapterTitle))
            _lastChapterTitle = chapterTitle;

        UpdateProgressDisplay(progress, _lastChapterTitle);

        // Save progress on every location message — except while a
        // book is still being opened: the page's first report is its
        // start position, and saving it would overwrite the stored
        // position before the restore has been applied. The display
        // state above (_lastCfi/_lastProgress, the progress bar) keeps
        // updating either way; only the persistence is deferred, and
        // the next genuine report after the restore saves as usual.
        if (_currentEntry != null && !_awaitingRestore)
        {
            try
            {
                LibraryService.UpdateProgress(_currentEntry.BookPath, progress,
                    string.IsNullOrEmpty(cfi) ? null : cfi);
                _currentEntry.Progress = progress;
                _currentEntry.LastLocation = cfi;
            }
            catch { /* Progress saving is best-effort. */ }
        }
        await Task.CompletedTask;
    }

    private void OnSelectionMessage(JsonElement root)
    {
        _lastSelectionText = root.TryGetProperty("text", out var t) ? t.GetString() ?? "" : "";
        _lastSelectionCfi = root.TryGetProperty("cfi", out var c) ? c.GetString() ?? "" : "";
        bool hasSelection = !string.IsNullOrWhiteSpace(_lastSelectionText);
        HighlightButton.IsEnabled = hasSelection;
        AddNoteButton.IsEnabled = hasSelection;
        DictionaryButton.IsEnabled = hasSelection;
    }

    private void OnFindResultMessage(JsonElement root)
    {
        int count = root.TryGetProperty("count", out var c) && c.TryGetInt32(out int n) ? n : 0;
        int index = root.TryGetProperty("index", out var i) && i.TryGetInt32(out int k) ? k : 0;
        FindResultText.Text = count > 0 ? $"{index + 1} of {count} matches" : "No matches";
    }

    private async Task OnChapterTextMessageAsync(JsonElement root)
    {
        string text = root.TryGetProperty("text", out var t) ? t.GetString() ?? "" : "";
        if (!_ttsPending)
            return;
        _ttsPending = false;
        if (string.IsNullOrWhiteSpace(text))
        {
            ReaderStatusText.Text = "Nothing to read aloud in this chapter.";
            return;
        }
        try
        {
            await _tts.SpeakAsync(text);
        }
        catch (Exception ex)
        {
            ReaderStatusText.Text = $"Couldn't read aloud: {ex.Message}";
        }
    }

    private void OnHighlightClickedMessage(JsonElement root)
    {
        string id = root.TryGetProperty("id", out var i) ? i.GetString() ?? "" : "";
        if (string.IsNullOrEmpty(id) || _currentBook == null)
            return;
        var annotations = LoadAnnotations();
        var note = annotations.Annotations.FirstOrDefault(a => a.Id == id);
        if (note != null && !string.IsNullOrEmpty(note.Note))
            ReaderStatusText.Text = note.Note;
        else if (note != null && !string.IsNullOrEmpty(note.SelectedText))
            ReaderStatusText.Text = note.SelectedText;
    }

    // Keyboard shortcuts pressed while the WebView2 has focus. The root
    // Grid's KeyDown handler does not fire then (the WebView2 is a
    // separate HWND that handles keys itself), so the reader page posts
    // these and the host performs the same actions as the KeyDown
    // handler. Escape is not posted: the page hides the footnote popup
    // itself, and the KeyDown handler closes the find box when it has
    // focus.
    private async Task OnShortcutMessageAsync(JsonElement root)
    {
        string action = root.TryGetProperty("action", out var a) ? a.GetString() ?? "" : "";
        switch (action)
        {
            case "find":
                if (ReaderActive)
                {
                    FindBox.Focus(FocusState.Programmatic);
                    FindBox.SelectAll();
                }
                break;
            case "open":
                await AddBookAsync();
                break;
            case "findNext":
                if (ReaderActive && !string.IsNullOrWhiteSpace(FindBox.Text))
                    await SendFindAsync("next");
                break;
            case "findPrev":
                if (ReaderActive && !string.IsNullOrWhiteSpace(FindBox.Text))
                    await SendFindAsync("prev");
                break;
            case "prev":
                if (ReaderActive)
                    await PostToReaderAsync(new { type = "prev" });
                break;
            case "next":
                if (ReaderActive)
                    await PostToReaderAsync(new { type = "next" });
                break;
            case "escape":
                // Posted by the reader page when Escape is pressed while
                // it has focus (the WebView2 handles keys itself, so the
                // host's XAML key handler never sees it). Exits fullscreen;
                // the find box cannot have focus while the page does, so
                // there is no find-box case to handle here.
                if (_isFullscreen)
                    SetFullscreen(false);
                break;
        }
    }

    private void CoreWebView2_NavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        if (!e.IsSuccess)
            ReaderStatusText.Text = "The reader page failed to load. Try reopening the book.";
    }

    // ---- Progress slider ----

    /// <summary>Minutes of reading left, at ~250 words per minute.</summary>
    private const double WordsPerMinute = 250;

    private static string FormatMinutesLeft(int wordsLeft)
    {
        if (wordsLeft <= 0)
            return "";
        double minutes = wordsLeft / WordsPerMinute;
        if (minutes < 1)
            return "less than a minute left";
        int whole = (int)Math.Round(minutes);
        return whole == 1 ? "1 min left" : $"{whole} min left";
    }

    private void UpdateProgressDisplay(double progress, string chapterTitle)
    {
        if (!_sliderDragging)
        {
            // Programmatic update: flag it so ValueChanged knows this
            // change came from a location report, not from the user
            // dragging the thumb.
            _isUpdatingProgress = true;
            ProgressSlider.Value = Math.Clamp(progress, 0, 1);
            _isUpdatingProgress = false;
        }
        string pct = $"{Math.Round(Math.Clamp(progress, 0, 1) * 100)}%";
        // Time left in the book, from the page's word count. The chapter
        // time is shown too when it is known and shorter than the book's.
        string timeLeft = "";
        if (_totalWords > 0)
        {
            int bookWordsLeft = (int)Math.Round(_totalWords * (1 - Math.Clamp(progress, 0, 1)));
            timeLeft = FormatMinutesLeft(bookWordsLeft);
        }

        string chapterTimeLeft = "";
        if (_chapterWordsLeft > 0 && _totalWords > 0)
        {
            int bookWordsLeft = (int)Math.Round(_totalWords * (1 - Math.Clamp(progress, 0, 1)));
            if (_chapterWordsLeft < bookWordsLeft)
                chapterTimeLeft = FormatMinutesLeft(_chapterWordsLeft);
        }

        string status = string.IsNullOrEmpty(chapterTitle) ? pct : $"{chapterTitle} — {pct}";
        if (timeLeft.Length > 0)
            status += $" — {timeLeft}";
        if (chapterTimeLeft.Length > 0)
            status += $" ({chapterTimeLeft} in chapter)";
        ReaderStatusText.Text = status;
    }

    private void ProgressSlider_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        _sliderDragging = true;
    }

    private async void ProgressSlider_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        await FinishSliderSeekAsync();
    }

    private async void ProgressSlider_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        await FinishSliderSeekAsync();
    }

    private async Task FinishSliderSeekAsync()
    {
        // The final seek when a drag ends. PointerReleased is unreliable
        // on a Slider thumb drag in WinUI 3 (the Slider's own pointer
        // handling can swallow the release), which left the slider doing
        // nothing at all; PointerCaptureLost fires when the drag ends
        // regardless, so it backs up the release. The _sliderDragging
        // guard means only the first of the two runs the seek.
        if (!_sliderDragging)
            return;
        _sliderDragging = false;
        // The slider seeks: send the dragged fraction to the page, which
        // maps it to a reading position (EPUB: CFI via generated locations;
        // HTML/PDF: the matching page). The page reports the new location
        // back, which updates the slider to the position actually reached.
        double target = Math.Clamp(ProgressSlider.Value, 0, 1);
        StartupLog.Write($"Seek (release): target={target:F3}");
        await PostToReaderAsync(new { type = "seek", progress = target });
    }

    private async void ProgressSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        // Live seek while dragging, like the font size slider: the page
        // re-renders as the thumb moves instead of only on release.
        // A programmatic update (a location report moving the slider) is
        // skipped via _isUpdatingProgress. A user drag is detected here,
        // not in PointerPressed: the Slider's thumb swallows the press
        // (marks it handled), so a XAML-attached PointerPressed handler
        // never fires and _sliderDragging was never set — which left the
        // slider doing nothing at all, live or on release. Setting
        // _sliderDragging here means the drag is recognised the moment
        // the thumb moves, and the release handlers can run the final
        // seek.
        if (_isUpdatingProgress)
            return;
        _sliderDragging = true;
        // Throttle so a fast drag doesn't flood the reader page with seek
        // messages; the final position is still applied exactly on release.
        if ((DateTime.Now - _lastSeekAt).TotalMilliseconds < 100)
            return;
        _lastSeekAt = DateTime.Now;
        double target = Math.Clamp(ProgressSlider.Value, 0, 1);
        StartupLog.Write($"Seek (drag): target={target:F3}");
        await PostToReaderAsync(new { type = "seek", progress = target });
    }

    // ---- Page navigation ----

    private async void PrevPageButton_Click(object sender, RoutedEventArgs e) =>
        await PostToReaderAsync(new { type = "prev" });

    private async void NextPageButton_Click(object sender, RoutedEventArgs e) =>
        await PostToReaderAsync(new { type = "next" });

    // ---- Find ----

    private async void FindButton_Click(object sender, RoutedEventArgs e) => await SendFindAsync("first");

    private async void FindBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Enter)
        {
            await SendFindAsync("first");
            e.Handled = true;
        }
    }

    private async Task SendFindAsync(string direction)
    {
        string text = FindBox.Text.Trim();
        if (string.IsNullOrEmpty(text))
            return;
        FindResultText.Text = "Searching…";
        await PostToReaderAsync(new { type = "find", text, direction, scope = _findScope });
    }

    // Find scope (Whole book / Chapter / Current page). Changing it
    // re-runs the current search under the new scope, if there is one.
    private string _findScope = "book";

    private async void FindScopeComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (FindScopeComboBox.SelectedItem is ComboBoxItem item &&
            item.Tag is string tag && !string.IsNullOrEmpty(tag))
        {
            _findScope = tag;
        }
        if (!string.IsNullOrWhiteSpace(FindBox.Text))
            await SendFindAsync("first");
    }

    // ---- Bookmarks / annotations ----

    private BookAnnotations LoadAnnotations()
    {
        if (_currentEntry == null)
            return new BookAnnotations();
        try
        {
            return AnnotationsService.Load(_currentEntry.BookPath);
        }
        catch
        {
            return new BookAnnotations();
        }
    }

    private void SaveAnnotations(BookAnnotations annotations)
    {
        if (_currentEntry == null)
            return;
        try
        {
            AnnotationsService.Save(_currentEntry.BookPath, annotations);
        }
        catch (Exception ex)
        {
            ReaderStatusText.Text = $"Couldn't save bookmarks: {ex.Message}";
        }
    }

    private async Task LoadBookmarksListAsync()
    {
        _bookmarkItems.Clear();
        if (_currentBook == null)
            return;
        var annotations = LoadAnnotations();
        foreach (var b in annotations.Bookmarks)
        {
            _bookmarkItems.Add(new BookmarkListItem
            {
                Id = b.Id,
                Label = string.IsNullOrEmpty(b.Label) ? (b.Location ?? "Bookmark") : b.Label,
                Kind = "Bookmark",
                Location = b.Location,
            });
        }
        foreach (var a in annotations.Annotations)
        {
            _bookmarkItems.Add(new BookmarkListItem
            {
                Id = a.Id,
                Label = string.IsNullOrEmpty(a.Note) ? (a.SelectedText ?? "Highlight") : a.Note,
                Kind = string.IsNullOrEmpty(a.Note) ? "Highlight" : "Note",
                Location = a.Location,
            });
        }
        await Task.CompletedTask;
        UpdateBookmarksEmptyState();
    }

    private void UpdateBookmarksEmptyState()
    {
        bool empty = _bookmarkItems.Count == 0;
        BookmarksEmptyText.Visibility = empty
            ? Microsoft.UI.Xaml.Visibility.Visible
            : Microsoft.UI.Xaml.Visibility.Collapsed;
        BookmarksListView.Visibility = empty
            ? Microsoft.UI.Xaml.Visibility.Collapsed
            : Microsoft.UI.Xaml.Visibility.Visible;
    }

    // The "Bookmarks" button in the title bar: refresh the list, then
    // show the flyout explicitly. (It used to rely on Button.Flyout
    // auto-show with no Click handler, so with no bookmarks saved yet
    // it opened an empty list and looked like it did nothing.)
    private async void BookmarksButton_Click(object sender, RoutedEventArgs e)
    {
        await LoadBookmarksListAsync();
        Microsoft.UI.Xaml.Controls.Primitives.FlyoutBase.ShowAttachedFlyout(BookmarksButton);
    }

    private async void BookmarkButton_Click(object sender, RoutedEventArgs e)
    {
        if (_currentBook == null || string.IsNullOrEmpty(_lastCfi))
        {
            ReaderStatusText.Text = "No reading position to bookmark yet.";
            return;
        }
        var annotations = LoadAnnotations();
        annotations.Bookmarks.Add(new Bookmark
        {
            Id = Guid.NewGuid().ToString("N"),
            Location = _lastCfi,
            Label = string.IsNullOrEmpty(_lastChapterTitle) ? "Bookmark" : _lastChapterTitle,
            Created = DateTime.Now,
        });
        SaveAnnotations(annotations);
        await LoadBookmarksListAsync();
        ReaderStatusText.Text = "Bookmark added.";
    }

    private async void BookmarksListView_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is BookmarkListItem item && !string.IsNullOrEmpty(item.Location))
        {
            BookmarksFlyout.Hide();
            await PostToReaderAsync(new { type = "goTo", cfi = item.Location });
        }
    }

    private async void BookmarkDeleteButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not string id)
            return;
        var annotations = LoadAnnotations();
        annotations.Bookmarks.RemoveAll(b => b.Id == id);
        // Also remove the highlight with this id from the page, if it is one.
        annotations.Annotations.RemoveAll(a => a.Id == id);
        SaveAnnotations(annotations);
        await PostToReaderAsync(new { type = "removeHighlight", id });
        await LoadBookmarksListAsync();
    }

    /// <summary>
    /// The highlight colour chosen in the Highlight button's flyout,
    /// validated against the names the reader page knows (a hand-edited
    /// settings file could contain anything).
    /// </summary>
    private string ChosenHighlightColor =>
        _settings.HighlightColor is "yellow" or "green" or "blue" or "pink" or "orange"
            ? _settings.HighlightColor
            : "yellow";

    // One colour in the Highlight button's flyout was picked: it
    // becomes the remembered colour (Add note uses it too, and it
    // persists), and the current selection is highlighted with it.
    private async void HighlightColorItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuFlyoutItem item || item.Tag is not string color)
            return;
        _settings.HighlightColor = color;
        SaveSettings();
        await CreateHighlightAsync(color);
    }

    private async Task CreateHighlightAsync(string color)
    {
        if (_currentBook == null || string.IsNullOrEmpty(_lastSelectionCfi))
            return;
        string id = Guid.NewGuid().ToString("N");
        await PostToReaderAsync(new
        {
            type = "addHighlight",
            id,
            cfi = _lastSelectionCfi,
            color,
            note = "",
        });
        var annotations = LoadAnnotations();
        annotations.Annotations.Add(new Annotation
        {
            Id = id,
            Location = _lastSelectionCfi,
            SelectedText = _lastSelectionText,
            Color = color,
            Note = null,
            Created = DateTime.Now,
        });
        SaveAnnotations(annotations);
        await LoadBookmarksListAsync();
        ReaderStatusText.Text = "Highlight added.";
        await PostToReaderAsync(new { type = "clearSelection" });
    }

    private async void AddNoteButton_Click(object sender, RoutedEventArgs e)
    {
        if (_currentBook == null || string.IsNullOrEmpty(_lastSelectionCfi))
            return;

        var noteBox = new TextBox
        {
            PlaceholderText = "Write a note…",
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            Height = 120,
        };
        var dialog = new ContentDialog
        {
            Title = "Add note",
            Content = noteBox,
            PrimaryButtonText = "Save",
            CloseButtonText = "Cancel",
            XamlRoot = Content.XamlRoot,
        };
        var result = await dialog.ShowAsync();
        if (result != ContentDialogResult.Primary)
            return;

        string note = noteBox.Text.Trim();
        string color = ChosenHighlightColor;
        string id = Guid.NewGuid().ToString("N");
        await PostToReaderAsync(new
        {
            type = "addHighlight",
            id,
            cfi = _lastSelectionCfi,
            color,
            note,
        });
        var annotations = LoadAnnotations();
        annotations.Annotations.Add(new Annotation
        {
            Id = id,
            Location = _lastSelectionCfi,
            SelectedText = _lastSelectionText,
            Color = color,
            Note = note,
            Created = DateTime.Now,
        });
        SaveAnnotations(annotations);
        await LoadBookmarksListAsync();
        ReaderStatusText.Text = "Note added.";
        await PostToReaderAsync(new { type = "clearSelection" });
    }

    // ---- Dictionary ----

    private async void DictionaryWikipedia_Click(object sender, RoutedEventArgs e) =>
        await LookupSelectionAsync("https://en.wikipedia.org/wiki/");

    private async void DictionaryWiktionary_Click(object sender, RoutedEventArgs e) =>
        await LookupSelectionAsync("https://en.wiktionary.org/wiki/");

    private async Task LookupSelectionAsync(string baseUrl)
    {
        string word = FirstWord(_lastSelectionText);
        if (string.IsNullOrEmpty(word))
            return;
        try
        {
            await Launcher.LaunchUriAsync(new Uri(baseUrl + Uri.EscapeDataString(word)));
        }
        catch (Exception ex)
        {
            ReaderStatusText.Text = $"Couldn't open the dictionary: {ex.Message}";
        }
    }

    private static string FirstWord(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return "";
        // Take the first word, stripping surrounding punctuation.
        string word = text.Trim().Split(new[] { ' ', '\t', '\r', '\n' },
            StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
        return word.Trim(".,;:!?\"'()[]{}<>".ToCharArray());
    }

    // ---- Text to speech ----

    private async void TtsPlayButton_Click(object sender, RoutedEventArgs e)
    {
        if (_currentBook == null)
            return;
        // Playing already, or paused mid-chapter: resume the existing
        // speech. (A paused player reports IsSpeaking == false, so
        // without the IsPaused check Play fell through and restarted
        // the chapter from the beginning.)
        if (_tts.IsSpeaking || _tts.IsPaused)
        {
            _tts.Resume();
            return;
        }
        // Ask the page for the current chapter's text; chapterText arrives
        // via WebMessageReceived and starts the speech (see OnChapterTextMessageAsync).
        _ttsPending = true;
        ReaderStatusText.Text = "Getting the chapter text…";
        await PostToReaderAsync(new { type = "getText" });
    }

    private void TtsPauseButton_Click(object sender, RoutedEventArgs e)
    {
        try { _tts.Pause(); } catch { /* TTS must never crash the app. */ }
    }

    private void TtsStopButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            _ttsPending = false;
            _tts.Stop();
        }
        catch { /* TTS must never crash the app. */ }
    }

    // ---- Reader appearance controls ----

    // Fill the toolbar's font picker with every font installed on this
    // PC, each item shown in its own font so the list is a preview.
    // The saved font is kept even if it is no longer installed.
    private void PopulateFontFamilyComboBox()
    {
        var families = Services.SystemFonts.GetFamilies();
        _applyingSettings = true;
        try
        {
            FontFamilyComboBox.Items.Clear();
            foreach (var name in families)
            {
                FontFamilyComboBox.Items.Add(new ComboBoxItem
                {
                    Content = name,
                    FontFamily = new Microsoft.UI.Xaml.Media.FontFamily(name),
                });
            }
            if (!string.IsNullOrEmpty(_settings.FontFamily) &&
                !families.Contains(_settings.FontFamily, StringComparer.OrdinalIgnoreCase))
            {
                FontFamilyComboBox.Items.Add(new ComboBoxItem
                {
                    Content = _settings.FontFamily,
                    FontFamily = new Microsoft.UI.Xaml.Media.FontFamily(_settings.FontFamily),
                });
            }
        }
        finally
        {
            _applyingSettings = false;
        }
    }

    private async void FontFamilyComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_applyingSettings)
            return;
        if ((FontFamilyComboBox.SelectedItem as ComboBoxItem)?.Content?.ToString() is string family &&
            !string.IsNullOrEmpty(family))
        {
            _settings.FontFamily = family;
            SaveSettings();
            await PostToReaderAsync(new
            {
                type = "setFont",
                family = _settings.FontFamily,
                size = _settings.FontSize,
                lineHeight = _settings.LineSpacing,
                margin = _settings.Margin,
                align = _settings.TextAlign,
            });
        }
    }

    private void ApplySettingsToControls()
    {
        _applyingSettings = true;
        try
        {
            SelectComboBoxItem(ThemeComboBox, _settings.Theme);
            SelectComboBoxItem(FontFamilyComboBox, _settings.FontFamily);
            FontSizeSlider.Value = Math.Clamp(_settings.FontSize, 12, 32);
            // The read-aloud voice: empty means the system default.
            _tts.VoiceId = _settings.TtsVoiceId ?? "";
        }
        finally
        {
            _applyingSettings = false;
        }
    }

    private static void SelectComboBoxItem(ComboBox comboBox, string value)
    {
        foreach (var item in comboBox.Items.OfType<ComboBoxItem>())
        {
            if (string.Equals(item.Content?.ToString(), value, StringComparison.OrdinalIgnoreCase))
            {
                comboBox.SelectedItem = item;
                return;
            }
        }
        if (comboBox.Items.Count > 0)
            comboBox.SelectedIndex = 0;
    }

    private async void ThemeComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_applyingSettings)
            return;
        if ((ThemeComboBox.SelectedItem as ComboBoxItem)?.Content?.ToString() is string theme)
        {
            _settings.Theme = theme;
            SaveSettings();
            await PostToReaderAsync(new { type = "setTheme", theme });
        }
    }

    private async void FontSizeSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        // !_settingsReady covers construction: the slider is coerced to
        // its minimum (12) while the window is built, and this handler
        // writes _settings.FontSize before SaveSettings is even reached
        // — without the check, ApplySettingsToControls would then read
        // the stomped 12 back instead of the loaded value.
        if (_applyingSettings || !_settingsReady)
            return;
        _settings.FontSize = e.NewValue;
        SaveSettings();
        await PostToReaderAsync(new
        {
            type = "setFont",
            family = _settings.FontFamily,
            size = _settings.FontSize,
            lineHeight = _settings.LineSpacing,
            margin = _settings.Margin,
            align = _settings.TextAlign,
        });
    }

    private void SaveSettings()
    {
        // Central gate: nothing writes the settings file until startup
        // has loaded the saved settings and applied them to the
        // controls. A control event during construction (the font
        // slider being coerced to its minimum) must never clobber the
        // file with defaults. Every save in the app funnels through
        // here, so this one check covers all current and future callers.
        if (!_settingsReady)
            return;
        try { SettingsService.Save(_settings); } catch { /* Best effort. */ }
    }

    // ---- Settings / metadata / OPDS dialogs ----

    private async void LibrarySettingsButton_Click(object sender, RoutedEventArgs e) => await OpenSettingsDialogAsync();

    private async void AboutButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new AboutDialog { XamlRoot = Content.XamlRoot };
        await dialog.ShowAsync();
    }

    private async Task OpenSettingsDialogAsync()
    {
        string oldFolder = _settings.LibraryFolder ?? "";
        var dialog = new SettingsDialog
        {
            Settings = _settings,
            WindowHandle = WindowNative.GetWindowHandle(this),
            XamlRoot = Content.XamlRoot,
        };
        var result = await dialog.ShowAsync();
        if (result != ContentDialogResult.Primary)
            return;
        _settings = dialog.Settings;
        SaveSettings();
        ApplySettingsToControls();
        if (_currentBook != null)
            await SendSettingsToReaderAsync();
        if (!string.Equals(oldFolder, _settings.LibraryFolder ?? "", StringComparison.OrdinalIgnoreCase))
            await ScanLibraryFolderAsync();
    }

    private async void MetadataButton_Click(object sender, RoutedEventArgs e)
    {
        if (_currentBook == null)
            return;
        var dialog = new MetadataDialog(_currentBook) { XamlRoot = Content.XamlRoot };
        await dialog.ShowAsync();
    }

    private async void OpdsButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpdsDialog { XamlRoot = Content.XamlRoot };
        dialog.BookAdded += async (s, args) =>
        {
            _library = LibraryService.Load();
            RefreshLibraryView();
            LibraryStatusText.Text = "Book downloaded and added to the library.";
            await Task.CompletedTask;
        };
        await dialog.ShowAsync();
    }

    // ---- Keyboard accelerators ----

    private bool ReaderActive => _currentBook != null && ReaderView.Visibility == Visibility.Visible;

    private static bool FocusIsInTextBox() =>
        FocusManager.GetFocusedElement() is TextBox;

    // Keyboard shortcuts for when a WinUI control has focus (the book
    // page posts its own shortcuts while the WebView2 has focus). This
    // is a plain KeyDown handler, not XAML KeyboardAccelerators: the
    // accelerators were attached to the root Grid, and WinUI shows an
    // accelerator's key combination ("Ctrl+F") as a tooltip on hover
    // over the element that owns it — the Grid covers the whole window,
    // so the tooltip appeared when hovering over anything. There is no
    // accelerator here now, so there is no tooltip to show.
    private async void RootGrid_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        // The Ctrl state is read live: the book (WebView2) and the
        // toolbar (WinUI) track Ctrl separately, and moving focus
        // between them can lose the key-up, so a stale Ctrl must not
        // turn a plain key into a shortcut. A real Ctrl+F still has
        // Ctrl held at this point.
        var ctrlState = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control);
        bool ctrl = ctrlState.HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        var shiftState = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift);
        bool shift = shiftState.HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

        // Ctrl+F — focus the find box.
        if (ctrl && e.Key == VirtualKey.F)
        {
            if (!ReaderActive)
                return;
            e.Handled = true;
            FindBox.Focus(FocusState.Programmatic);
            FindBox.SelectAll();
            return;
        }

        // Ctrl+O — add a book.
        if (ctrl && e.Key == VirtualKey.O)
        {
            e.Handled = true;
            await AddBookAsync();
            return;
        }

        // F3 / Shift+F3 — next / previous match.
        if (e.Key == VirtualKey.F3)
        {
            if (!ReaderActive || string.IsNullOrWhiteSpace(FindBox.Text))
                return;
            e.Handled = true;
            await SendFindAsync(shift ? "prev" : "next");
            return;
        }

        // Escape — fullscreen first (the chrome is hidden, so the find
        // box cannot have focus while fullscreen is on), then the find
        // box. It never leaves the reader view: a book that is open
        // stays open, and the library is already shown when no book
        // is open.
        if (e.Key == VirtualKey.Escape)
        {
            if (_isFullscreen)
            {
                e.Handled = true;
                SetFullscreen(false);
                return;
            }
            if (ReferenceEquals(FocusManager.GetFocusedElement(), FindBox))
            {
                e.Handled = true;
                FindBox.Text = "";
                FindResultText.Text = "";
                // Move focus back to the reader page.
                _readerWebView?.Focus(FocusState.Programmatic);
            }
            return;
        }

        // Page turn keys — not while typing in a text box.
        if (FocusIsInTextBox())
            return;
        if (e.Key == VirtualKey.Left || e.Key == VirtualKey.PageUp)
        {
            if (!ReaderActive)
                return;
            e.Handled = true;
            await PostToReaderAsync(new { type = "prev" });
            return;
        }
        if (e.Key == VirtualKey.Right || e.Key == VirtualKey.PageDown)
        {
            if (!ReaderActive)
                return;
            e.Handled = true;
            await PostToReaderAsync(new { type = "next" });
            return;
        }
    }
}

/// <summary>One library entry as shown in the book grid.</summary>
public sealed class LibraryItem : INotifyPropertyChanged
{
    public LibraryEntry Entry { get; }
    public string Title => Entry.Title;
    public string AuthorsText => MainWindowAuthorsText(Entry.Authors);
    public double Progress => Entry.Progress;
    public string ProgressText => Entry.Progress > 0
        ? $"{Math.Round(Entry.Progress * 100)}% read"
        : "Not started";
    public BitmapImage? CoverImage { get; }

    public LibraryItem(LibraryEntry entry)
    {
        Entry = entry;
        if (!string.IsNullOrEmpty(entry.CoverPath) && File.Exists(entry.CoverPath))
        {
            try { CoverImage = new BitmapImage(new Uri(entry.CoverPath)); }
            catch { CoverImage = null; }
        }
    }

    private static string MainWindowAuthorsText(object? authors) => authors switch
    {
        null => "",
        string s => s,
        IEnumerable<string> list => string.Join(", ", list),
        IEnumerable e => string.Join(", ", e.Cast<object>()),
        _ => authors.ToString() ?? "",
    };

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>One flattened table-of-contents entry; Indent grows with Level.</summary>
public sealed class TocItem
{
    public required string Title { get; init; }
    public string? Href { get; init; }
    public Thickness Indent { get; init; }
}

/// <summary>One bookmark or annotation in the bookmarks flyout list.</summary>
public sealed class BookmarkListItem
{
    public required string Id { get; init; }
    public required string Label { get; init; }
    public required string Kind { get; init; }
    public string? Location { get; init; }
}
