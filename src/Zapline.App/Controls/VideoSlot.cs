using Avalonia;
using Avalonia.Controls;

namespace Zapline.App.Controls;

/// <summary>
/// Marks where the (single, never reparented) video host should appear. A page sets VideoSlot.IsSlot="True" on a
/// placeholder; the window positions its root-level VideoHost over the attached, visible slot (spec §5.1).
/// </summary>
public static class VideoSlot
{
    public static readonly AttachedProperty<bool> IsSlotProperty =
        AvaloniaProperty.RegisterAttached<Control, bool>("IsSlot", typeof(VideoSlot));

    private static readonly List<WeakReference<Control>> Slots = [];

    static VideoSlot()
    {
        IsSlotProperty.Changed.AddClassHandler<Control>((control, e) =>
        {
            Slots.RemoveAll(w => !w.TryGetTarget(out var c) || ReferenceEquals(c, control));
            if (e.GetNewValue<bool>())
            {
                Slots.Add(new WeakReference<Control>(control));
            }
        });
    }

    public static bool GetIsSlot(Control control) => control.GetValue(IsSlotProperty);

    public static void SetIsSlot(Control control, bool value) => control.SetValue(IsSlotProperty, value);

    /// <summary>The slot currently in <paramref name="root"/>'s visual tree and effectively visible, if any.</summary>
    public static Control? Find(Visual root)
    {
        foreach (var weak in Slots)
        {
            if (weak.TryGetTarget(out var c) && c.IsEffectivelyVisible && TopLevel.GetTopLevel(c) == TopLevel.GetTopLevel(root)
                && c.Bounds.Width > 0)
            {
                return c;
            }
        }

        return null;
    }
}
