using Zapline.App.Services;

namespace Zapline.App.Tests;

[Collection("ErrorLog")]
public sealed class ErrorLogTests
{
    [Fact]
    public void Write_MasksCredentialsInTheFile_AndNeverThrows()
    {
        var dir = Path.Combine(Path.GetTempPath(), "zapline-errorlog", Guid.NewGuid().ToString("N"));
        try
        {
            ErrorLog.Initialize(dir);

            ErrorLog.Write("test", new InvalidOperationException("boom http://prov.example/live/alice/s3cret/1.ts"));

            var text = File.ReadAllText(Path.Combine(dir, "zapline.log"));
            Assert.Contains("boom", text, StringComparison.Ordinal);
            Assert.DoesNotContain("alice", text, StringComparison.Ordinal);
            Assert.DoesNotContain("s3cret", text, StringComparison.Ordinal);
        }
        finally
        {
            ErrorLog.Initialize(null);
            Directory.Delete(dir, true);
        }

        ErrorLog.Write("no file configured", new Exception("x")); // Trace only
    }
}
