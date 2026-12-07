namespace Zapline.Core.Storage;

/// <summary>
/// Where Core reports a failure it handled on purpose (and the caller never sees), so the app can put it in its error log.
/// The exception text is not masked here: the sink must redact it.
/// </summary>
public static class BackgroundFailures
{
    /// <summary>Set once at startup by the app (context, exception). Null in tests that do not look.</summary>
    public static Action<string, Exception>? Sink { get; set; }

    internal static void Report(string context, Exception ex)
    {
        try
        {
            Sink?.Invoke(context, ex);
        }
        catch (Exception)
        {
            // reporting must never become the next failure
        }
    }
}
