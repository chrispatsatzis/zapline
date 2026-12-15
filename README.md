<h1 align="center">
  <img src="docs/images/zapline-banner.webp" width="100%" alt="Zapline">
</h1>

<p align="center">Watch live TV and browse your own IPTV library on Windows.</p>

<p align="center">
  <a href="https://github.com/chrispatsatzis/zapline/releases"><img src="docs/images/download-windows.png" width="184" height="44" alt="Download the Windows installer from the Releases page"></a>
  <a href="https://github.com/chrispatsatzis/zapline/releases"><img src="docs/images/download-portable.png" width="140" height="44" alt="Download the portable ZIP from the Releases page"></a>
</p>
<p align="center">
  Windows x64 · <a href="https://github.com/chrispatsatzis/zapline/releases">Releases and notes</a>
  · <a href="#build-from-source">Build from source</a>
</p>

[![Zapline Live TV showing a channel list, a video preview, and programme details](docs/images/live.webp)](docs/images/live.webp)

Pick a channel to see it play beside the list, then go fullscreen when you find something worth watching. Save your favorites and hide the categories you rarely use. For movies and series from an Xtream source, Zapline remembers where you stopped.

<table>
  <thead>
    <tr>
      <th width="50%">Programme guide</th>
      <th width="50%">Search your library</th>
    </tr>
  </thead>
  <tbody>
    <tr>
      <td><a href="docs/images/guide.webp"><img src="docs/images/guide.webp" alt="Zapline programme guide with channel rows and a timeline"></a></td>
      <td><a href="docs/images/search.webp"><img src="docs/images/search.webp" alt="Zapline search results displayed over the Live TV screen"></a></td>
    </tr>
    <tr>
      <td>Add an XMLTV feed to see what's on now and later.</td>
      <td>Press <kbd>Ctrl</kbd>+<kbd>F</kbd> to find channels, movies, and series from one box.</td>
    </tr>
  </tbody>
</table>

## Get started

1. Download `Zapline-win-Setup.exe` from the newest release and run it. Or download `Zapline-win-Portable.zip`, extract it to a writable folder and open `Zapline.exe`; a portable copy keeps its data in that folder.
2. On first start, choose **Download** to get the playback engine. Zapline downloads it once, about 50 MB, straight from its publishers (libmpv from shinchiro's mpv builds on GitHub, the Vulkan loader from LunarG) and checks it against pinned SHA-256 checksums. This step needs an internet connection.
3. Open an M3U file, paste a playlist URL, or sign in to your Xtream provider. If your provider gave you a separate XMLTV guide URL, add it in Settings.

**Updates.** About 30 seconds after it starts, Zapline checks whether a newer version exists, and shows a notice in the title bar if one does. It downloads the update only when you choose **Download**, and the update is applied when you choose **Restart to update** or close Zapline. You can check by hand, or turn off "Check for updates when Zapline starts", in Settings → About. Zapline only contacts GitHub to check for new versions and sends nothing about you or your library.

**Coming from 0.1.0-preview.3 or earlier?** Those versions can't update themselves. Install the new version once by hand; your sources, favorites and settings in `%APPDATA%\Zapline` are kept. For the portable ZIP, extract the new version into a new folder and move the old folder's `data` folder into it.

**Usage.** Zapline is a player. It includes no channels, playlists, or subscriptions. Use it with streams you’re authorized to watch. The screenshots use a demo playlist.

### Why isn't libmpv included?

Zapline downloads libmpv and the Vulkan loader from their upstream publishers on first start. See the [third-party notices](THIRD-PARTY-NOTICES.md) for their sources and licenses.

## Build from source

Install the .NET 10 SDK on Windows, then run these commands from the repo root.

```powershell
powershell -ExecutionPolicy Bypass -File scripts/fetch-libmpv.ps1
dotnet build Zapline.slnx
dotnet test Zapline.slnx
dotnet run --project src/Zapline.App -c Release
```

To make the installer, the portable ZIP and the update packages, run the packaging script.

```powershell
powershell -ExecutionPolicy Bypass -File scripts/package-windows.ps1 -Version 0.2.0-preview.1
```

Packages are written to `artifacts/release/<version>/`. They don't contain libmpv; Zapline downloads it on first start. Local packages are unsigned and may trigger Windows SmartScreen. `scripts/test-local-update.ps1` builds two local versions and checks the whole update path (first-run download, notice, consent, restart) against a local feed, without touching an installed Zapline.

### macOS

Zapline runs on macOS 15 or later on Apple silicon, the oldest macOS that .NET 10 supports. You need [Homebrew](https://brew.sh), mpv, and the .NET 10 SDK.

1. Install mpv. It provides libmpv, the playback engine Zapline uses.

   ```bash
   brew install mpv
   ```

2. Install the .NET 10 SDK with the macOS installer from the [.NET 10 download page](https://dotnet.microsoft.com/download/dotnet/10.0). Don't use `brew install --cask dotnet-sdk`: it installs a newer SDK, and this repo builds with .NET 10. Without admin rights, use Microsoft's install script instead, which puts the SDK in `~/.dotnet`.

   ```bash
   curl -sSL https://dot.net/v1/dotnet-install.sh -o dotnet-install.sh
   bash dotnet-install.sh --channel 10.0
   export PATH="$HOME/.dotnet:$PATH"   # add this line to ~/.zshrc as well
   ```

   From the repo root, `dotnet --version` should print a 10.0 version.

3. Build, test, and run Zapline from the repo root.

   ```bash
   dotnet build Zapline.slnx
   dotnet test Zapline.slnx
   dotnet run --project src/Zapline.App -c Release
   ```

On first launch, open an M3U file, paste a playlist URL, or sign in to your Xtream provider. Saved passwords are encrypted with a key kept in your login keychain. After you rebuild Zapline, macOS may ask whether Zapline can use that key; choose **Always Allow**. Your settings and library live in `~/Library/Application Support/Zapline`. Shortcuts use <kbd>⌘</kbd> where Windows uses <kbd>Ctrl</kbd>.

To make `Zapline.app`, packed as a DMG and a ZIP, run the packaging script.

```bash
scripts/package-macos.sh 0.2.0-preview.1
```

Packages are written to `artifacts/release/<version>/`. To install, open the DMG and drag Zapline to Applications. The app includes the .NET runtime but not libmpv. On Apple silicon, choose **Download** on first start: Zapline downloads its own libmpv build once, about 25 MB, from this repository's releases and checks it against a pinned SHA-256 checksum. An Intel Mac needs `brew install mpv` instead; without it, Zapline shows an alert at launch. The Mac app doesn't update itself; download newer versions from the [Releases page](https://github.com/chrispatsatzis/zapline/releases). The app is ad-hoc signed and not notarized, so the first time you open a copy downloaded from the internet, macOS blocks it: choose **Open Anyway** in System Settings > Privacy & Security.

If you develop in WSL, `scripts/win.sh` mirrors the checkout to `C:\dev\zapline` and runs the command you give it with the Windows toolchain. Fetch the native DLLs on the Windows side once, and again if the lock file changes. You can also build and run the cross-platform tests on Linux.

## License

Zapline is licensed under [GPL-3.0-or-later](LICENSE). See the [third-party notices](THIRD-PARTY-NOTICES.md) for what the Windows and macOS packages include and where the playback downloads come from.
