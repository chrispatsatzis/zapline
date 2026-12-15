using Avalonia.Input;

namespace Zapline.App;

/// <summary>
/// The command key of a shortcut: Ctrl, and on macOS also ⌘ (what Mac users press). Ctrl keeps working on macOS too, so the
/// shortcuts behave the same everywhere. The labels in the views follow the platform (OnPlatform).
/// </summary>
internal static class Shortcut
{
    /// <summary>True when <paramref name="modifiers"/> is exactly the command key plus <paramref name="extra"/>.</summary>
    public static bool IsCommand(KeyModifiers modifiers, KeyModifiers extra = KeyModifiers.None) =>
        modifiers == (KeyModifiers.Control | extra) || (OperatingSystem.IsMacOS() && modifiers == (KeyModifiers.Meta | extra));

    /// <summary>True when the command key is among <paramref name="modifiers"/> (with or without others).</summary>
    public static bool HasCommand(KeyModifiers modifiers) =>
        modifiers.HasFlag(KeyModifiers.Control) || (OperatingSystem.IsMacOS() && modifiers.HasFlag(KeyModifiers.Meta));
}
