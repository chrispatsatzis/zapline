<h1 align="center">
  <img src="docs/images/zapline-banner.webp" width="100%" alt="Zapline">
</h1>

<p align="center">An IPTV player for Windows.</p>

<p align="center">
  <a href="https://github.com/chrispatsatzis/zapline/releases/latest/download/Zapline-win-Setup.exe"><strong>Download for Windows</strong></a>
  · <a href="https://github.com/chrispatsatzis/zapline/releases/latest/download/Zapline-win-Portable.zip">Portable ZIP</a>
  · <a href="#build-from-source">Build from source</a>
</p>

![Zapline Live TV showing a channel list, a video preview, and programme details](docs/images/live.webp)

## Watching TV

Pick a channel to preview it beside the list, then go fullscreen when you find something to watch. Add an XMLTV guide to see what's on now and what's coming up.

Search works across channels, movies, and series. You can save favorites, hide categories you rarely use, and resume movies or episodes from an Xtream library where you left off.

<details>
  <summary>See the programme guide</summary>
  <br>
  <img src="docs/images/guide.webp" alt="Zapline programme guide showing channels and a timeline">
</details>

## Get started

Zapline runs on Windows x64. Get **Zapline-win-Setup.exe** from [Releases](https://github.com/chrispatsatzis/zapline/releases), or extract **Zapline-win-Portable.zip** and open **Zapline.exe**.

The first time you open Zapline, it asks before downloading the playback engine from its upstream publishers. You’ll need an internet connection and a writable Zapline folder.

On first launch, open an M3U file, paste a playlist URL, or sign in to your Xtream provider. If your provider gave you a separate guide URL, add it in Settings. Zapline uses your own sources. The screenshots use demo channels.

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

If you develop in WSL, `scripts/win.sh` mirrors the checkout to `C:\dev\zapline` and runs the command you give it with the Windows toolchain. Fetch the native DLLs on the Windows side once, and again if the lock file changes. You can also build and run the cross-platform tests on Linux.

## License

Zapline is licensed under [GPL-3.0-or-later](LICENSE). See the [third-party notices](THIRD-PARTY-NOTICES.md) for what the Windows package includes and where the playback downloads come from.

[Code signing policy](docs/code-signing.md)
