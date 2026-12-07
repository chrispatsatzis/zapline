using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Zapline.App.ViewModels;

namespace Zapline.App.Views;

public sealed partial class SettingsView : UserControl
{
    public SettingsView() => InitializeComponent();

    /// <summary>The section index scrolls its card into view.</summary>
    private void OnSectionSelected(object? sender, SelectionChangedEventArgs e)
    {
        if (SectionIndex.SelectedItem is ListBoxItem { Content: string name })
        {
            SectionPanel.Children.OfType<Border>().FirstOrDefault(b => b.Name == $"{name}Card")?.BringIntoView();
        }
    }

    private async void OnBrowseFile(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is not SourceEditorViewModel editor || TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage)
        {
            return;
        }

        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Choose an M3U playlist",
            AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("Playlists") { Patterns = ["*.m3u", "*.m3u8", "*.m3u.gz"] }, FilePickerFileTypes.All],
        });
        if (files.Count > 0 && files[0].TryGetLocalPath() is { } path)
        {
            editor.M3uFilePath = path;
        }
    }
}
