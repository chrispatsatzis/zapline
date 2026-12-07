using Zapline.Core.Models;

namespace Zapline.Core.Sources;

public sealed class SourceException(SyncErrorKind kind, string message, Exception? inner = null, int? httpStatus = null)
    : Exception(message, inner)
{
    public SyncErrorKind Kind { get; } = kind;

    /// <summary>The HTTP status the server answered with, or null when there was no answer (connection, timeout, a body that broke off).</summary>
    public int? HttpStatus { get; } = httpStatus;

    /// <summary>True when the failure says nothing about whether the server is reachable at all (it answered, with an error status).</summary>
    public bool ServerAnswered => HttpStatus is not null;
}
