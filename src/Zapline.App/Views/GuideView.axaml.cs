using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Zapline.App.Controls;
using Zapline.App.ViewModels;

namespace Zapline.App.Views;

public partial class GuideView : UserControl
{
    private GuideViewModel? _vm;

    public GuideView()
    {
        InitializeComponent();
        AddHandler(GuideRowStrip.ProgrammePressedEvent, OnProgrammePressed);
        GuideRows.AddHandler(KeyDownEvent, OnRowsKeyDown, RoutingStrategies.Tunnel);
        GuideRows.AddHandler(PointerWheelChangedEvent, OnRowsWheel, RoutingStrategies.Tunnel);
    }

    protected override void OnAttachedToVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        GuideMenuPanel.DataContext = TopLevel.GetTopLevel(this)?.DataContext; // the ShellViewModel (the panel's x:DataType)
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_vm is not null)
        {
            _vm.ScrollToIndexRequested -= OnScrollRequested;
        }

        _vm = DataContext as GuideViewModel;
        if (_vm is not null)
        {
            _vm.ScrollToIndexRequested += OnScrollRequested;
        }
    }

    protected override void OnDetachedFromVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (_vm is not null)
        {
            _vm.ScrollToIndexRequested -= OnScrollRequested;
        }
    }

    private async void OnChooseGuideChannel(object? sender, RoutedEventArgs e)
    {
        if (_vm is { } vm && (sender as Avalonia.StyledElement)?.DataContext is ChannelItem { IsLoaded: true } row)
        {
            Control anchor = GuideRows.ContainerFromItem(row) ?? GuideRows;
            await GuideMatchPanel.ShowAsync(anchor, vm.OpenGuideMatch(row));
        }
    }

    private void OnScrollRequested(int index)
    {
        GuideRows.ScrollIntoView(index);
        // The container is realized only after the scroll's layout pass, so focus it then (like Live's FocusList);
        // without it the arrow keys went nowhere after opening the Guide from the rail.
        // Only when focus is lost or already in the rows: never take it from the category picker or the options flyout's fields.
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
            if (focused is not null && !(focused is Avalonia.Visual v && (v == GuideRows || GuideRows.IsVisualAncestorOf(v))))
            {
                return;
            }

            if (GuideRows.ContainerFromIndex(index) is { } container)
            {
                container.Focus(NavigationMethod.Directional);
            }
            else
            {
                GuideRows.Focus();
            }
        }, Avalonia.Threading.DispatcherPriority.Background);
    }

    private void OnProgrammePressed(object? sender, ProgrammePressedEventArgs e)
    {
        if (_vm is null || (e.Source as Control)?.DataContext is not ChannelItem { IsLoaded: true } row)
        {
            return;
        }

        _vm.Select(row, e.Programme);
        if (e.ClickCount == 2)
        {
            _vm.Watch();
        }

        e.Handled = true;
    }

    /// <summary>← → walk programmes, Enter watches; ↑ ↓ PgUp PgDn Home End stay with the ListBox (rows).</summary>
    private void OnRowsKeyDown(object? sender, KeyEventArgs e)
    {
        if (_vm is null || e.KeyModifiers != KeyModifiers.None)
        {
            return;
        }

        switch (e.Key)
        {
            case Key.Left:
                _vm.MoveProgramme(-1);
                e.Handled = true;
                break;
            case Key.Right:
                _vm.MoveProgramme(+1);
                e.Handled = true;
                break;
            case Key.Enter:
                _vm.Watch();
                e.Handled = true;
                break;
        }
    }

    /// <summary>Shift+wheel (or a horizontal wheel) moves through time half an hour per notch.</summary>
    private void OnRowsWheel(object? sender, PointerWheelEventArgs e)
    {
        if (_vm is null)
        {
            return;
        }

        var delta = e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? e.Delta.Y : e.Delta.X;
        if (delta == 0)
        {
            return;
        }

        _vm.ScrollMinutes -= Math.Sign(delta) * 30;
        e.Handled = true;
    }
}
