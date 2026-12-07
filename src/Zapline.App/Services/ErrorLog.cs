using System.Diagnostics;
using System.Globalization;
using Zapline.Core.Sources;

namespace Zapline.App.Services;

/// <summary>
/// Where unexpected exceptions go: Trace plus a size-capped logs\zapline.log. Everything is masked first
/// (<see cref="Redact.Text"/>), because exception text can carry stream URLs with the provider account in them.
/// Never throws.
/// </summary>
internal static class ErrorLog
{
    private const long MaxBytes = 512 * 1024;
    private static readonly object Gate = new();
    private static string? _file;

    /// <summary>Points the log at <paramref name="logsDirectory"/> (null/unset: Trace only).</summary>
    public static void Initialize(string? logsDirectory)
    {
        lock (Gate)
        {
            _file = logsDirectory is null ? null : Path.Combine(logsDirectory, "zapline.log");
        }
    }

    public static void Write(string context, Exception ex) => Append(context, ex.ToString());

    /// <summary>A handled failure worth keeping (fixed text, still masked): automatic guide and library refreshes.</summary>
    public static void Note(string context, string text) => Append(context, text);

    private static void Append(string context, string text)
    {
        try
        {
            var line = string.Create(CultureInfo.InvariantCulture, $"{DateTimeOffset.Now:O} {context}: {Redact.Text(text)}");
            Trace.TraceError(line);
            lock (Gate)
            {
                if (_file is null)
                {
                    return;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
                if (File.Exists(_file) && new FileInfo(_file).Length > MaxBytes)
                {
                    File.Move(_file, _file + ".1", overwrite: true);
                }

                File.AppendAllText(_file, line + Environment.NewLine);
            }
        }
        catch (Exception)
        {
            // logging is a last resort: it must not become the next crash
        }
    }
}
