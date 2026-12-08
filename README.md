<h1 align="center">
  <img src="docs/images/zapline-banner.webp" width="100%" alt="Zapline">
</h1>

<p align="center">Watch live TV and browse your own IPTV library on Windows.</p>

<p align="center">
  <a href="https://github.com/chrispatsatzis/zapline/releases/latest/download/Zapline-win-Setup.exe"><img src="docs/images/download-windows.png" width="184" height="44" alt="Download the Windows installer"></a>
  <a href="https://github.com/chrispatsatzis/zapline/releases/latest/download/Zapline-win-Portable.zip"><img src="docs/images/download-portable.png" width="140" height="44" alt="Download the portable ZIP"></a>
</p>
<p align="center">
  Windows x64 · <a href="https://github.com/chrispatsatzis/zapline/releases/latest">Release notes</a>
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

1. Run the installer, or extract the portable ZIP to a writable folder and open `Zapline.exe`.
2. On first launch, approve the playback engine download. This step needs an internet connection.
3. Open an M3U file, paste a playlist URL, or sign in to your Xtream provider. If your provider gave you a separate XMLTV guide URL, add it in Settings.

**Usage.** Zapline is a player. It includes no channels, playlists, or subscriptions. Use it with streams you’re authorized to watch. The screenshots use a demo playlist.

## Build from source

Install the .NET 10 SDK on Windows, then run these commands from the repo root.

```powershell
powershell -ExecutionPolicy Bypass -File scripts/fetch-libmpv.ps1
dotnet build Zapline.slnx
dotnet test Zapline.slnx
dotnet run --project src/Zapline.App -c Release
```

To make the installer and portable ZIP, run the packaging script.

```powershell
powershell -ExecutionPolicy Bypass -File scripts/package-windows.ps1 -Version 0.1.0-preview.3
```

Packages are written to `artifacts/release/<version>/`. Local preview packages are unsigned and may trigger Windows SmartScreen.

### macOS

Zapline runs on macOS 12 or later on Apple silicon. You need [Homebrew](https://brew.sh), mpv, and the .NET 10 SDK.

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
scripts/package-macos.sh 0.1.0-preview.3
```

Packages are written to `artifacts/release/<version>/`. To install, open the DMG and drag Zapline to Applications. The app includes the .NET runtime but not libmpv, so every Mac that runs it needs `brew install mpv`; without it, Zapline shows an alert at launch. The app is ad-hoc signed and not notarized, so the first time you open a copy downloaded from the internet, macOS blocks it: choose **Open Anyway** in System Settings > Privacy & Security (on macOS 14 and earlier, Control-click the app and choose Open).

If you develop in WSL, `scripts/win.sh` mirrors the checkout to `C:\dev\zapline` and runs the command you give it with the Windows toolchain. Fetch the native DLLs on the Windows side once, and again if the lock file changes. You can also build and run the cross-platform tests on Linux.

## License

Zapline is licensed under [GPL-3.0-or-later](LICENSE). See the [third-party notices](THIRD-PARTY-NOTICES.md) for what the Windows and macOS packages include and where the playback downloads come from.

[Code signing policy](docs/code-signing.md)
