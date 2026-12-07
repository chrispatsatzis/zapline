using Zapline.Core.Epg;
using Zapline.Core.Storage;

namespace Zapline.App.Tests;

/// <summary>Writes a guide straight into a test catalog: guide channels "g{c}" named "Channel {c}" (matched by name).</summary>
internal static class TestGuide
{
    public static async Task AddAsync(ProfileDatabase db, int channels, DateTimeOffset from, int count, int minutes = 60)
    {
        var w = new EpgWriter(db);
        await w.BeginAsync(default);
        for (var c = 0; c < channels; c++)
        {
            await w.AddChannelAsync(new XmltvChannel($"g{c}", [$"Channel {c}"]), default);
        }

        for (var c = 0; c < channels; c++)
        {
            for (var i = 0; i < count; i++)
            {
                var start = from.AddMinutes(i * minutes).ToUnixTimeSeconds();
                await w.AddProgrammeAsync(new XmltvProgramme($"g{c}", start, start + minutes * 60, $"Show {c}-{i}", $"About show {c}-{i}"), default);
            }
        }

        await w.CommitAsync(new EpgWriter.CommitOptions(), default);
    }
}
