using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Zapline.App.ViewModels;

namespace Zapline.App.Views;

public sealed partial class LiveView : UserControl
{
    private const double RowHeight = 56;
    private LiveViewModel? _vm;
    private bool _attached;
    private bool _subscribed;
    private int _scrollRequests;

    public LiveView()
    {
        InitializeComponent();
        ChannelList.AddHandler(KeyDownEvent, OnListKeyDown, RoutingStrategies.Tunnel);
        // Pinned categories (All, Favorites, Recent) have nothing to hide: no context menu for them.
        CategoryList.AddHandler(ContextRequestedEvent, OnCategoryContextRequested, RoutingStrategies.Tunnel);
        // At the minimum window size the preview column is too narrow for the title and both actions on one line.
        DetailRow.SizeChanged += (_, e) => DetailRow.Classes.Set("compact", e.NewSize.Width < 460);
        // Keep the video slot 16:9 and as wide as the preview column. On a wide, maximized window it stops growing where it
        // would push the channel's details and schedule out of view; the text below always uses the full width.
        // Now/next and today's schedule sit side by side under the video once the column is wide enough.
        Preview.SizeChanged += (_, e) =>
        {
            SizeSlot(e.NewSize);
            ArrangeLower(e.NewSize.Width >= WideLower);
        };
        ArrangeLower(false);
        // The schedule has no size while the pane is hidden (fullscreen, or the page not shown): a scroll asked for then
        // is lost, so it is repeated when the schedule gets its size.
        ScheduleScroll.SizeChanged += (_, e) =>
        {
            if (e.PreviousSize.Height <= 0 && e.NewSize.Height > 0)
            {
                Dispatcher.UIThread.Post(ScrollScheduleToNow, DispatcherPriority.Background);
            }
        };
    }

    internal const double MinSlotCap = 1100, DetailsReserve = 360;

    /// <summary>From this column width on, now/next and today's schedule sit side by side under the video.</summary>
    internal const double WideLower = 900;

    private void ArrangeLower(bool wide)
    {
        if (Lower.Classes.Contains("wide") == wide && Grid.GetRow(ScheduleBlock) == (wide ? 0 : 1)) { return; }
        Lower.Classes.Set("wide", wide);
        Grid.SetColumnSpan(NowNextCard, wide ? 1 : 3);
        NowNextCard.Margin = wide ? default : new Thickness(0, 0, 0, 16);
        Grid.SetRow(ScheduleBlock, wide ? 0 : 1);
        Grid.SetRowSpan(ScheduleBlock, wide ? 2 : 1);
        Grid.SetColumn(ScheduleBlock, wide ? 2 : 0);
        Grid.SetColumnSpan(ScheduleBlock, wide ? 1 : 3);
    }

    private void SizeSlot(Size pane)
    {
        var width = Math.Min(pane.Width, Math.Max(MinSlotCap, (pane.Height - DetailsReserve) * 16 / 9));
        width = Math.Max(0, Math.Round(width));
        var height = Math.Round(width * 9 / 16);
        if (double.IsNaN(Slot.Width) || Math.Abs(Slot.Width - width) > 0.5) { Slot.Width = width; }
        if (double.IsNaN(Slot.Height) || Math.Abs(Slot.Height - height) > 0.5) { Slot.Height = height; }
    }

    /// <summary>Keyboard focus to the selected row, else the first realized row (focus alone doesn't select).</summary>
    public void FocusList()
    {
        var target = ChannelList.SelectedItem is { } item
            ? ChannelList.ContainerFromItem(item)
            : ChannelList.GetRealizedContainers().FirstOrDefault();
        if (target is null || !target.Focus())
        {
            ChannelList.Focus();
        }
    }

    public void FocusFilter()
    {
        FilterBox.Focus();
        FilterBox.SelectAll();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        Unsubscribe();
        _vm = DataContext as LiveViewModel;
        if (_attached)
        {
            Subscribe();
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        Subscribe();
        Dispatcher.UIThread.Post(FocusList, DispatcherPriority.Background);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _attached = false;
        Unsubscribe();
        base.OnDetachedFromVisualTree(e);
    }

    private void Subscribe()
    {
        if (_vm is not null && !_subscribed)
        {
            _vm.ScrollToIndexRequested += OnScrollRequested;
            _vm.ScheduleNowIndexChanged += OnScheduleNowIndexChanged;
            _vm.PropertyChanged += OnViewModelPropertyChanged;
            _subscribed = true;
        }
    }

    private void Unsubscribe()
    {
        if (_vm is not null && _subscribed)
        {
            _vm.ScrollToIndexRequested -= OnScrollRequested;
            _vm.ScheduleNowIndexChanged -= OnScheduleNowIndexChanged;
            _vm.PropertyChanged -= OnViewModelPropertyChanged;
        }

        _subscribed = false;
    }

    private void OnCategoryContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (e.Source is StyledElement { DataContext: CategoryItem { CanHide: false } })
        {
            e.Handled = true;
        }
    }

    private void OnScheduleNowIndexChanged(int index) =>
        Dispatcher.UIThread.Post(() => ScrollScheduleToNow(index), DispatcherPriority.Background);

    /// <summary>The current programme goes near the top of the schedule, so what comes next is visible below it.</summary>
    private void ScrollScheduleToNow() =>
        ScrollScheduleToNow(_vm is null ? -1 : _vm.Schedule.ToList().FindIndex(s => s.IsNow));

    private void ScrollScheduleToNow(int index)
    {
        if (index < 0 || ScheduleList.ContainerFromIndex(index) is not { } container
            || container.TranslatePoint(default, ScheduleList) is not { } at)
        {
            return;
        }

        ScheduleScroll.Offset = new Vector(0, Math.Max(0, at.Y - container.Bounds.Height));
    }

    private void OnScrollRequested(int index)
    {
        _scrollRequests++;
        ChannelList.ScrollIntoView(index);
        RestoreListFocusSoon();
    }

    /// <summary>
    /// Review I1: a replaced ItemsSource (every catalog swap, category switch or filter) recycles the focused row and keyboard
    /// focus falls to nothing, so the arrow keys die. Put it back on the selected row, but only when focus is lost or sits on
    /// the list's own chrome or another row: never take it from the filter box or any other control.
    /// </summary>
    private void RestoreListFocusSoon() => Dispatcher.UIThread.Post(() =>
    {
        if (!_attached || !IsEffectivelyVisible)
        {
            return;
        }

        var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
        var lost = focused is null
                   || focused == ChannelList
                   || (focused is Visual v && ChannelList.IsVisualAncestorOf(v)
                       && (v is not ListBoxItem item || (ChannelList.SelectedItem is not null && !ReferenceEquals(item.DataContext, ChannelList.SelectedItem))));
        if (lost)
        {
            FocusList();
        }
    }, DispatcherPriority.Background);

    /// <summary>
    /// A new list (category switch, filter, refresh) starts at its top: the ListBox would otherwise keep the old pixel
    /// offset and show the new list from somewhere in the middle. A scroll request that arrives right after (the
    /// selected channel is kept) wins over this reset.
    /// </summary>
    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(LiveViewModel.Channels))
        {
            return;
        }

        RestoreListFocusSoon();
        if (_vm?.KeepsScrollPosition == true)
        {
            return; // the same list, refreshed: stay where the user is
        }

        var requests = _scrollRequests;
        ResetScroll();
        Dispatcher.UIThread.Post(() =>
        {
            if (requests == _scrollRequests)
            {
                ResetScroll();
            }
        }, DispatcherPriority.Loaded);
    }

    private void ResetScroll()
    {
        if (ChannelList.Scroll is { } scroll && scroll.Offset.Y > 0)
        {
            scroll.Offset = new Vector(scroll.Offset.X, 0);
        }
    }

    /// <summary>
    /// PgUp/PgDn by a page of rows and Home/End, handled here because the virtualizing panel doesn't page. In
    /// fullscreen the window's tunnel handler sees these keys first and zaps instead.
    /// </summary>
    private void OnListKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyModifiers != KeyModifiers.None || ChannelList.ItemCount == 0)
        {
            return;
        }

        var page = Math.Max(1, (int)(ChannelList.Bounds.Height / RowHeight) - 1);
        var current = Math.Max(0, ChannelList.SelectedIndex);
        int? target = e.Key switch
        {
            Key.PageDown => current + page,
            Key.PageUp => current - page,
            Key.Home => 0,
            Key.End => ChannelList.ItemCount - 1,
            _ => null,
        };
        if (target is not { } index)
        {
            return;
        }

        index = Math.Clamp(index, 0, ChannelList.ItemCount - 1);
        ChannelList.SelectedIndex = index;
        ChannelList.ScrollIntoView(index);
        ChannelList.ContainerFromIndex(index)?.Focus(NavigationMethod.Directional);
        e.Handled = true;
    }

    private async void OnChangeGuideMatch(object? sender, RoutedEventArgs e)
    {
        if (_vm is { Detail: not null } vm && sender is Control anchor)
        {
            await GuideMatchPanel.ShowAsync(anchor, vm.OpenGuideMatch());
        }
    }

    private void OnChannelDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (e.Source is Visual v && v.FindAncestorOfType<ToggleButton>() is null && v is not ToggleButton && _vm is not null)
        {
            _ = _vm.PlaySelectedFullscreenCommand.ExecuteAsync(null);
        }
    }

    private void OnHideCategory(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: CategoryItem category } && _vm is not null)
        {
            _ = _vm.HideCategoryCommand.ExecuteAsync(category);
        }
    }
}
