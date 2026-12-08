using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Zapline.App.ViewModels;

namespace Zapline.App.Views;

public sealed partial class MoviesView : UserControl
{
    public MoviesView()
    {
        InitializeComponent();
        // Pinned categories (Continue watching, Favorites, All) have nothing to hide: no context menu for them.
        CategoryList.AddHandler(ContextRequestedEvent, OnCategoryContextRequested, RoutingStrategies.Tunnel);
        AddHandler(KeyDownEvent, OnPageKeyDown, RoutingStrategies.Tunnel); // before the ListBox consumes Enter (review I2)
    }

    private MoviesViewModel? Vm => DataContext as MoviesViewModel;

    private LibraryPageViewModel? _hooked;

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        Unhook();
        if (DataContext is LibraryPageViewModel page)
        {
            _hooked = page;
            page.SelectionRestored += OnSelectionRestored;
            page.PropertyChanged += OnPagePropertyChanged;
        }
    }

    protected override void OnDetachedFromVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        Unhook();
    }

    private void Unhook()
    {
        if (_hooked is { } page)
        {
            page.SelectionRestored -= OnSelectionRestored;
            page.PropertyChanged -= OnPagePropertyChanged;
            _hooked = null;
        }
    }

    /// <summary>
    /// A new list (category, sort or filter change, refresh) starts at its top: the ListBox would otherwise keep the old pixel
    /// offset and show the new list from somewhere in the middle (visual review V4). A re-selected row is scrolled into view
    /// afterwards by <see cref="OnSelectionRestored"/>, which runs at a lower priority.
    /// </summary>
    private void OnPagePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(LibraryPageViewModel.Items))
        {
            ResetScroll();
            Dispatcher.UIThread.Post(ResetScroll, DispatcherPriority.Loaded);
        }
    }

    private void ResetScroll()
    {
        if (MovieList.Scroll is { } scroll && scroll.Offset.Y > 0)
        {
            scroll.Offset = new Vector(scroll.Offset.X, 0);
        }
    }

    /// <summary>After a reload re-selected a row (the player view closed, a swap): the keyboard goes back to it, but never from the filter box (review I3).</summary>
    private void OnSelectionRestored(int index) => Dispatcher.UIThread.Post(() =>
    {
        if (IsEffectivelyVisible && index < MovieList.ItemCount)
        {
            MovieList.ScrollIntoView(index);
        }

        var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() as Visual;
        if (IsEffectivelyVisible && (focused is null || (this.IsVisualAncestorOf(focused) && focused is not TextBox)))
        {
            FocusList();
        }
    }, DispatcherPriority.Background);

    /// <summary>Focuses the list when the focus was lost with the player view (it is on nothing), never over the filter box.</summary>
    internal void FocusListIfLost()
    {
        var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() as Visual;
        if (IsEffectivelyVisible && focused is null)
        {
            FocusList();
        }
    }

    /// <summary>Puts the keyboard on the selected row (or the first realized one).</summary>
    internal void FocusList()
    {
        var index = MovieList.SelectedIndex;
        if (index >= 0)
        {
            MovieList.ScrollIntoView(index);
        }

        (index >= 0 ? MovieList.ContainerFromIndex(index) : MovieList.GetRealizedContainers().FirstOrDefault())?.Focus();
    }

    protected override void OnAttachedToVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Dispatcher.UIThread.Post(() => (MovieList.SelectedItem is { } item ? MovieList.ContainerFromItem(item) : MovieList.GetRealizedContainers().FirstOrDefault())
            ?.Focus(), DispatcherPriority.Background);
    }

    private void OnCategoryContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (e.Source is StyledElement { DataContext: LibraryCategoryItem { CanHide: false } })
        {
            e.Handled = true;
        }
    }

    private void OnHideCategory(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: LibraryCategoryItem category } && Vm is { } vm)
        {
            _ = vm.HideCategoryCommand.ExecuteAsync(category);
        }
    }

    /// <summary>The plot shows eight lines; "More" shows all of it and "Less" folds it again.</summary>
    private void OnPlotMore(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Parent: Panel panel } button && panel.Children.OfType<TextBlock>().FirstOrDefault() is { } plot)
        {
            var expand = plot.MaxLines != 0;
            plot.MaxLines = expand ? 0 : 8;
            button.Content = expand ? "Less" : "More";
        }
    }

    private void OnMovieDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (Vm?.Detail is { } detail)
        {
            _ = detail.PlayCommand.ExecuteAsync(null);
        }
    }

    /// <summary>Enter plays, S toggles the favorite, / focuses the filter; none of them while typing in a text box.</summary>
    private void OnPageKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyModifiers != KeyModifiers.None || e.Source is TextBox || Vm is not { } vm)
        {
            return;
        }

        switch (e.Key)
        {
            case Key.Enter when vm.Detail is { } detail && !MainWindow.ActivatesOnKey(e.Source):
                _ = detail.PlayCommand.ExecuteAsync(null);
                e.Handled = true;
                break;
            case Key.S when vm.Detail is { } detail:
                _ = detail.ToggleFavoriteCommand.ExecuteAsync(null);
                e.Handled = true;
                break;
            case Key.Oem2:
                FilterBox.Focus();
                FilterBox.SelectAll();
                e.Handled = true;
                break;
        }
    }
}
