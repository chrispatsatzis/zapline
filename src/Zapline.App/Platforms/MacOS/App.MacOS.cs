using System.Runtime.Versioning;
using Zapline.Player;

namespace Zapline.App;

public sealed partial class App
{
    /// <summary>
    /// Zapline.app with its own engine (<see cref="MacPlaybackEngine.Prepare()"/>): the player once it is installed, else the
    /// first-run window. Otherwise Homebrew's libmpv, which Program has already checked.
    /// </summary>
    [SupportedOSPlatform("macos")]
    private static PlayerStart StartMacPlayer()
    {
        if (MacPlaybackEngine.Prepare() is not { } engine)
        {
            return new PlayerStart(null, new PlayerService(PlayerOptions()), null);
        }

        return engine.IsReady ? TryCreatePlayer(engine) : new PlayerStart(engine, null, null);
    }
}
