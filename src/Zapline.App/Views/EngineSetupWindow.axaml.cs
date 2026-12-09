using Avalonia.Controls;
using Zapline.App.ViewModels;

namespace Zapline.App.Views;

/// <summary>Spec §9: the first-run playback-engine window (D2). Closing it mid-download cancels the download.</summary>
public sealed partial class EngineSetupWindow : Window
{
    public EngineSetupWindow()
    {
        InitializeComponent();
        Closing += (_, _) => (DataContext as EngineSetupViewModel)?.CancelCommand.Execute(null);
    }
}
