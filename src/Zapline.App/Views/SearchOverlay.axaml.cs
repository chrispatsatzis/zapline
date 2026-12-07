using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Zapline.App.ViewModels;

namespace Zapline.App.Views;

/// <summary>D8 search overlay. Permanent child of the window root; visibility follows <c>IsSearchOpen</c>.</summary>
public sealed partial class SearchOverlay : UserControl
{
    public SearchOverlay()
    {
        InitializeComponent();
    }

    private ShellViewModel? Shell => DataContext as ShellViewModel;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.Property == IsVisibleProperty && IsVisible)
        {
            // Background priority, posted after MainWindow's leave-fullscreen focus post (same priority, FIFO), so it wins.
            Dispatcher.UIThread.Post(FocusBox, DispatcherPriority.Background);
        }
    }

    /// <summary>Focuses the search box and selects its text (opening, and Ctrl+F while the overlay is already open).</summary>
    public void FocusBox()
    {
        SearchBox.Focus();
        SearchBox.SelectAll();
    }

    private void OnBackdropPressed(object? sender, PointerPressedEventArgs e)
    {
        Shell?.CloseSearch();
        e.Handled = true;
    }

    private void OnCardPressed(object? sender, PointerPressedEventArgs e) => e.Handled = true;

    private void OnClearClick(object? sender, RoutedEventArgs e)
    {
        if (Shell?.Search is { } search)
        {
            search.Text = "";
        }

        SearchBox.Focus();
    }

    private void OnBoxKeyDown(object? sender, KeyEventArgs e)
    {
        if (Shell?.Search is not { } search)
        {
            return;
        }

        switch (e.Key)
        {
            case Key.Down:
                search.MoveSelection(+1);
                BringSelectedIntoView();
                e.Handled = true;
                break;
            case Key.Up:
                search.MoveSelection(-1);
                BringSelectedIntoView();
                e.Handled = true;
                break;
            case Key.Enter:
                _ = search.OpenSelectedAsync(fullscreen: e.KeyModifiers.HasFlag(KeyModifiers.Control));
                e.Handled = true;
                break;
            case Key.Escape:
                Shell?.CloseSearch();
                e.Handled = true;
                break;
        }
    }

    private void BringSelectedIntoView() => Dispatcher.UIThread.Post(() =>
    {
        foreach (var button in this.GetVisualDescendants().OfType<Button>())
        {
            if (button.Classes.Contains("sel"))
            {
                button.BringIntoView();
                break;
            }
        }
    }, DispatcherPriority.Background);

    private void OnRowClick(object? sender, RoutedEventArgs e)
    {
        if (Shell?.Search is { } search && (sender as Control)?.DataContext is SearchRow row)
        {
            _ = search.OpenAsync(row, fullscreen: false);
        }
    }

    private void OnShowAllClick(object? sender, RoutedEventArgs e)
    {
        if (Shell?.Search is { } search && (sender as Control)?.DataContext is SearchGroupItem group)
        {
            _ = search.ShowAllAsync(group);
        }
    }
}
