namespace Zapline.Core.Profiles;

/// <summary>
/// User decision 4, D8: Settings → About → "Check for updates when Zapline starts". On by default. The check only asks GitHub
/// which versions exist; nothing downloads without the user's Download.
/// </summary>
public sealed record UpdateSettings(bool CheckOnStart = true)
{
    public static readonly UpdateSettings Default = new();
}
