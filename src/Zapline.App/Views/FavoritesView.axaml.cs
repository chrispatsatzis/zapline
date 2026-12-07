using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Zapline.App.ViewModels;

namespace Zapline.App.Views;

public sealed partial class FavoritesView : UserControl
{
    public FavoritesView()
    {
        InitializeComponent();
        AddHandler(KeyDownEvent, OnPageKeyDown, RoutingStrategies.Tunnel); // before the ListBox consumes Enter (review I2)
    }

    private FavoritesViewModel? Vm => DataContext as FavoritesViewModel;

    private FavoritesViewModel? _hooked;
    private bool _focusPending;

    private ListBox ListFor(string? kind) => kind switch
    {
        Zapline.Core.Models.ItemKind.Live => FavoriteChannels,
        Zapline.Core.Models.ItemKind.Movie => FavoriteMovies,
        _ => FavoriteSeries,
    };

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        Unhook();
        if (Vm is { } vm)
        {
            _hooked = vm;
            vm.PositionRestored += OnPositionRestored;
            vm.PropertyChanged += OnVmPropertyChanged;
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _focusPending = true; // review M7: the keyboard starts in the list, on its first row
        Dispatcher.UIThread.Post(FocusFirstRow, DispatcherPriority.Background);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        Unhook();
    }

    private void Unhook()
    {
        if (_hooked is { } vm)
        {
            vm.PositionRestored -= OnPositionRestored;
            vm.PropertyChanged -= OnVmPropertyChanged;
            _hooked = null;
        }
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_focusPending && e.PropertyName is nameof(FavoritesViewModel.IsLoading) or nameof(FavoritesViewModel.SelectedTab))
        {
            Dispatcher.UIThread.Post(FocusFirstRow, DispatcherPriority.Background);
        }
    }

    private void FocusFirstRow()
    {
        if (!_focusPending || Vm is not { IsLoading: false } vm || !IsEffectivelyVisible)
        {
            return;
        }

        var list = ListFor(vm.SelectedTab?.Kind);
        if (!list.IsVisible || list.ItemCount == 0)
        {
            return;
        }

        _focusPending = false;
        if (list.SelectedIndex < 0)
        {
            list.SelectedIndex = 0;
        }

        (list.ContainerFromIndex(list.SelectedIndex) ?? list).Focus();
    }

    /// <summary>After a removal: select the row now at that position, scroll to it and focus it, so Delete can go on (review I6).</summary>
    private void OnPositionRestored(string kind, int index) => Dispatcher.UIThread.Post(() =>
    {
        var list = ListFor(kind);
        if (!list.IsVisible || index >= list.ItemCount)
        {
            return;
        }

        list.SelectedIndex = index;
        list.ScrollIntoView(index);
        (list.ContainerFromIndex(index) ?? list).Focus();
    }, DispatcherPriority.Background);

    private void OnChannelDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (Vm is { } vm && FavoriteChannels.SelectedItem is ChannelItem item && e.Source is not ToggleButton)
        {
            _ = vm.OpenChannelCommand.ExecuteAsync(item);
        }
    }

    private void OnLibraryDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (Vm is { } vm && sender is ListBox { SelectedItem: LibraryItem item } && e.Source is not ToggleButton)
        {
            _ = (ReferenceEquals(sender, FavoriteMovies) ? vm.OpenMovieCommand : vm.OpenSeriesCommand).ExecuteAsync(item);
        }
    }

    /// <summary>Enter opens the selected row, Delete removes it from the favorites.</summary>
    private void OnPageKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyModifiers != KeyModifiers.None || Vm is not { } vm)
        {
            return;
        }

        var list = vm.SelectedTab?.Kind switch
        {
            Zapline.Core.Models.ItemKind.Live => FavoriteChannels,
            Zapline.Core.Models.ItemKind.Movie => FavoriteMovies,
            _ => FavoriteSeries,
        };
        if (list.SelectedItem is not { } row)
        {
            return;
        }

        switch (e.Key)
        {
            case Key.Enter when !MainWindow.ActivatesOnKey(e.Source):
                _ = row switch
                {
                    ChannelItem channel => vm.OpenChannelCommand.ExecuteAsync(channel),
                    LibraryItem item when ReferenceEquals(list, FavoriteMovies) => vm.OpenMovieCommand.ExecuteAsync(item),
                    LibraryItem item => vm.OpenSeriesCommand.ExecuteAsync(item),
                    _ => Task.CompletedTask,
                };
                e.Handled = true;
                break;
            case Key.Delete:
                _ = vm.RemoveCommand.ExecuteAsync(row);
                e.Handled = true;
                break;
        }
    }
}
