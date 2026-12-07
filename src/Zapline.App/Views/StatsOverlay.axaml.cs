using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Zapline.App.ViewModels;

namespace Zapline.App.Views;

public sealed partial class StatsOverlay : UserControl
{
    private int _copyGeneration;

    public StatsOverlay() => InitializeComponent();

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        SyncHostShown();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (DataContext is StatsViewModel vm)
        {
            vm.IsHostShown = false;
        }
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        SyncHostShown();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property.Name == nameof(IsEffectivelyVisible))
        {
            SyncHostShown();
        }
    }

    /// <summary>The overlay lives in the video frame, which is hidden on non-Live pages: don't poll while it is.</summary>
    private void SyncHostShown()
    {
        if (DataContext is StatsViewModel vm)
        {
            vm.IsHostShown = this.IsAttachedToVisualTree() && IsEffectivelyVisible;
        }
    }

    private async void OnCopy(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not StatsViewModel vm || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard)
        {
            return;
        }

        var generation = ++_copyGeneration;
        try
        {
            await clipboard.SetTextAsync(vm.CopyText);
            CopyLabel.Text = "Copied";
        }
        catch (Exception)
        {
            // Another process can hold the clipboard.
            CopyLabel.Text = "Copy failed";
        }

        await Task.Delay(1500);
        if (generation == _copyGeneration)
        {
            CopyLabel.Text = "Copy stats";
        }
    }
}
