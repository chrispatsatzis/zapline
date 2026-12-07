namespace Zapline.Core.Profiles;

/// <summary>The remembered player volume and mute state (app-level, in settings.json).</summary>
public interface IAudioSettings
{
    int Volume { get; }

    bool Muted { get; }

    void SaveAudio(int volume, bool muted);
}
