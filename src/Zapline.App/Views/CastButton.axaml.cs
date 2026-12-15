using Avalonia.Controls;
using Zapline.App.ViewModels;

namespace Zapline.App.Views;

public sealed partial class CastButton : UserControl
{
    public bool IsFlyoutOpen => MenuButton.Flyout?.IsOpen == true;

    public CastButton() => InitializeComponent();

    private void OnOpened(object? sender, EventArgs e)
    {
        if (DataContext is PlayerViewModel { CastMessage: null } player)
            player.FindCastDevicesCommand.Execute(null);
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        if (DataContext is PlayerViewModel player)
            player.FindCastDevicesCommand.Cancel();
    }
}
