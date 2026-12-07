using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Zapline.App.ViewModels;

namespace Zapline.App.Views;

public sealed partial class OnboardingView : UserControl
{
    public OnboardingView() => InitializeComponent();

    protected override void OnAttachedToVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        ServerBox.Focus();
    }

    private async void OnChooseFile(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not OnboardingViewModel vm || TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage)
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
            vm.M3uFilePath = path;
        }
    }
}
