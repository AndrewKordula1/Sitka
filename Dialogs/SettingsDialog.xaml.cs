using Sitka.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace Sitka.Dialogs;

public sealed partial class SettingsDialog : ContentDialog
{
    private ReaderSettings _settings = new();

    /// <summary>Set before showing; read after PrimaryButton ("Apply").</summary>
    public ReaderSettings Settings
    {
        get => _settings;
        set
        {
            _settings = value ?? new ReaderSettings();
            PopulateControls();
        }
    }

    /// <summary>The owning window's HWND, for the folder picker (unpackaged
    /// apps must initialise pickers with a window handle). Set by MainWindow.</summary>
    public nint WindowHandle { get; set; }

    public SettingsDialog()
    {
        InitializeComponent();
        PopulateFontFamilyComboBox();
        PopulateTtsVoiceComboBox();
        FontSizeSlider.ValueChanged += (s, e) =>
            FontSizeValueText.Text = $"{FontSizeSlider.Value:0} pt";
        LineSpacingSlider.ValueChanged += (s, e) =>
            LineSpacingValueText.Text = $"{LineSpacingSlider.Value:0.0}";
    }

    // Read-aloud voices installed on this PC, plus a "System default"
    // entry. The voice Id rides in Tag; Content is the display name.
    private void PopulateTtsVoiceComboBox()
    {
        TtsVoiceComboBox.Items.Clear();
        TtsVoiceComboBox.Items.Add(new ComboBoxItem { Content = "System default", Tag = "" });
        foreach (var voice in Services.TtsService.GetInstalledVoices())
        {
            TtsVoiceComboBox.Items.Add(new ComboBoxItem
            {
                Content = voice.DisplayName,
                Tag = voice.Id,
            });
        }
    }

    // Same installed-font list as the reader toolbar's font picker.
    private void PopulateFontFamilyComboBox()
    {
        FontFamilyComboBox.Items.Clear();
        foreach (var name in Services.SystemFonts.GetFamilies())
        {
            FontFamilyComboBox.Items.Add(new ComboBoxItem
            {
                Content = name,
                FontFamily = new Microsoft.UI.Xaml.Media.FontFamily(name),
            });
        }
    }

    private void PopulateControls()
    {
        // Keep the saved font selectable even if it is no longer installed.
        if (!string.IsNullOrEmpty(_settings.FontFamily) &&
            !FontFamilyComboBox.Items.OfType<ComboBoxItem>().Any(item =>
                string.Equals(item.Content?.ToString(), _settings.FontFamily,
                    StringComparison.OrdinalIgnoreCase)))
        {
            FontFamilyComboBox.Items.Add(new ComboBoxItem
            {
                Content = _settings.FontFamily,
                FontFamily = new Microsoft.UI.Xaml.Media.FontFamily(_settings.FontFamily),
            });
        }
        SelectComboBoxItem(FontFamilyComboBox, _settings.FontFamily);
        // A saved voice that is no longer installed falls back to the
        // "System default" entry (index 0).
        SelectComboBoxItemByTag(TtsVoiceComboBox, _settings.TtsVoiceId ?? "");
        FontSizeSlider.Value = Math.Clamp(_settings.FontSize, 12, 32);
        LineSpacingSlider.Value = Math.Clamp(_settings.LineSpacing, 1.2, 2.2);
        SelectComboBoxItem(ThemeComboBox, _settings.Theme);
        SelectComboBoxItemByTag(LayoutComboBox, _settings.Layout ?? "Single");
        HyphenationCheckBox.IsChecked = _settings.Hyphenation;
        LibraryFolderTextBox.Text = _settings.LibraryFolder ?? "";
        FontSizeValueText.Text = $"{FontSizeSlider.Value:0} pt";
        LineSpacingValueText.Text = $"{LineSpacingSlider.Value:0.0}";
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

    private static string SelectedComboBoxValue(ComboBox comboBox, string fallback) =>
        (comboBox.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? fallback;

    private static void SelectComboBoxItemByTag(ComboBox comboBox, string tag)
    {
        foreach (var item in comboBox.Items.OfType<ComboBoxItem>())
        {
            if (string.Equals(item.Tag?.ToString(), tag, StringComparison.Ordinal))
            {
                comboBox.SelectedItem = item;
                return;
            }
        }
        if (comboBox.Items.Count > 0)
            comboBox.SelectedIndex = 0;
    }

    private static string SelectedComboBoxTag(ComboBox comboBox, string fallback) =>
        (comboBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? fallback;

    private void ContentDialog_PrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        string layout = SelectedComboBoxTag(LayoutComboBox, _settings.Layout ?? "Single");
        _settings = new ReaderSettings
        {
            FontFamily = SelectedComboBoxValue(FontFamilyComboBox, _settings.FontFamily),
            FontSize = FontSizeSlider.Value,
            LineSpacing = LineSpacingSlider.Value,
            Theme = SelectedComboBoxValue(ThemeComboBox, _settings.Theme),
            Layout = layout,
            // Keep the legacy ReadingMode in step with Layout so an old
            // settings file (or a reader that only knows ReadingMode)
            // still sees the right mode.
            ReadingMode = string.Equals(layout, "Scrolled", StringComparison.OrdinalIgnoreCase)
                ? "Scrolled" : "Paginated",
            Hyphenation = HyphenationCheckBox.IsChecked == true,
            LibraryFolder = LibraryFolderTextBox.Text.Trim(),
            Margin = _settings.Margin,
            TextAlign = _settings.TextAlign,
            TtsVoiceId = SelectedComboBoxTag(TtsVoiceComboBox, _settings.TtsVoiceId),
            // Not edited in this dialog, but the rebuild must carry it
            // over: without this, applying Settings silently reset the
            // remembered highlight colour to the default.
            HighlightColor = _settings.HighlightColor,
        };
    }

    private async void BrowseButton_Click(object sender, RoutedEventArgs e)
    {
        var picker = new FolderPicker();
        picker.FileTypeFilter.Add("*");
        if (WindowHandle != 0)
            InitializeWithWindow.Initialize(picker, WindowHandle);
        var folder = await picker.PickSingleFolderAsync();
        if (folder != null)
            LibraryFolderTextBox.Text = folder.Path;
    }
}
