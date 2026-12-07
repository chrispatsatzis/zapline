namespace Zapline.Core.Models;

/// <summary>
/// One source plus its settings (spec §4.1). Secrets are never fields of this record: they live DPAPI-encrypted in
/// settings.json and are decrypted on demand into <see cref="ProfileSecrets"/>.
/// </summary>
public sealed record Profile(
    string Id,
    string Name,
    SourceKind Kind,
    string? M3uFilePath,
    string? XtreamServer,
    string UserAgent,
    LiveFormat LiveFormat,
    int RefreshHours,
    double EpgOffsetHours = 0,
    int EpgRefreshHours = 12)
{
    public const string DefaultUserAgent = "Zapline/0.2";

    public TimeSpan RefreshInterval => TimeSpan.FromHours(RefreshHours <= 0 ? 24 : RefreshHours);

    /// <summary>Spec §4.1: the guide's own refresh interval (12 h by default).</summary>
    public TimeSpan EpgRefreshInterval => TimeSpan.FromHours(EpgRefreshHours <= 0 ? 12 : EpgRefreshHours);

    /// <summary>Spec §4.1 EPG time offset (hours, may be negative), applied when the guide is read (deviation 1).</summary>
    public TimeSpan EpgOffset => TimeSpan.FromHours(EpgOffsetHours);
}

/// <summary>
/// Decrypted credentials. Never logged, never persisted in plaintext. <see cref="StreamCredentials"/> holds the
/// account pairs lifted out of M3U stream URLs during sync (see <c>Sources.StreamCredentials</c>); null means "keep
/// whatever is stored" when passed to <c>ProfileStore.Update</c>. <see cref="XmltvUrl"/> is the guide address the user
/// added (spec §4.7: a secret); null also means "keep" on update, and <c>ProfileStore.SetXmltvUrl</c> changes it.
/// </summary>
public sealed record ProfileSecrets(
    string? M3uUrl,
    string? XtreamUsername,
    string? XtreamPassword,
    IReadOnlyList<StreamCredential>? StreamCredentials = null,
    string? XmltvUrl = null)
{
    public static readonly ProfileSecrets None = new(null, null, null);

    /// <summary>Never prints a secret: the account, the playlist address and the guide address stay out of logs and test output.</summary>
    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append("(secrets redacted)");
        return true;
    }
}

/// <summary>A username/password pair found embedded in provider stream URLs.</summary>
public sealed record StreamCredential(string Username, string Password)
{
    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append("(secrets redacted)");
        return true;
    }
}
