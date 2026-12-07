using System.Text.Json;
using Zapline.Core.Models;
using Zapline.Core.Profiles;
using Zapline.Core.Sources;

namespace Zapline.Core.Sync;

/// <summary>Exception → fixed error kind and text for the M3 background phases. Never ex.Message: it can carry a URL or an account.</summary>
internal static class SyncErrors
{
    public static (SyncErrorKind Kind, string Message) Classify(Exception ex, CancellationToken ct, string noun) => ex switch
    {
        SourceException s => (s.Kind, s.Message),
        OperationCanceledException when ct.IsCancellationRequested => (SyncErrorKind.Cancelled, $"Getting the {noun} was cancelled."),
        HttpRequestException => (SyncErrorKind.Unreachable, SyncResult.Describe(SyncErrorKind.Unreachable)),
        TimeoutException or OperationCanceledException => (SyncErrorKind.Timeout, SyncResult.Describe(SyncErrorKind.Timeout)),
        JsonException => (SyncErrorKind.InvalidFormat, $"The provider's {noun} list couldn't be read."),
        Microsoft.Data.Sqlite.SqliteException or IOException or UnauthorizedAccessException or ObjectDisposedException =>
            (SyncErrorKind.StorageFailed, $"Couldn't save the {noun}. Check that Zapline can write to its data folder."),
        SettingsReadOnlyException => (SyncErrorKind.SettingsReadOnly, SyncResult.Describe(SyncErrorKind.SettingsReadOnly)),
        _ => (SyncErrorKind.InvalidFormat, $"Getting the {noun} failed."),
    };
}
