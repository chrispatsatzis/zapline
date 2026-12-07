using System.Text;

namespace Zapline.Player.Tests.Integration;

internal static class TestMedia
{
    /// <summary>A PCM 16-bit mono 8 kHz WAV of <paramref name="seconds"/> (a quiet 440 Hz tone): seekable, exact duration.</summary>
    public static byte[] Wav(double seconds)
    {
        const int rate = 8000;
        var samples = (int)(rate * seconds);
        using var ms = new MemoryStream();
        using (var w = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true))
        {
            w.Write("RIFF"u8); w.Write(36 + samples * 2); w.Write("WAVEfmt "u8);
            w.Write(16); w.Write((short)1); w.Write((short)1); w.Write(rate); w.Write(rate * 2); w.Write((short)2); w.Write((short)16);
            w.Write("data"u8); w.Write(samples * 2);
            for (var i = 0; i < samples; i++)
            {
                w.Write((short)(Math.Sin(2 * Math.PI * 440 * i / rate) * 2000));
            }
        }

        return ms.ToArray();
    }
}
