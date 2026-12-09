**Windows 10 or 11, 64-bit.** Download **Zapline-win-Setup.exe** to install Zapline, or **Zapline-win-Portable.zip** to run it from a folder of your choice: extract the zip and start `Zapline.exe` in it. A portable copy keeps its data in that folder.

**First start.** Zapline downloads its playback engine once, about 50 MB: libmpv from shinchiro's mpv builds on GitHub and the Vulkan loader from LunarG. It checks both against pinned SHA-256 checksums before using them. Zapline doesn't include libmpv in its own download; the README explains why.

**Updating from 0.1.0-preview.3 or earlier.** Those versions can't update themselves, so install Zapline {{VERSION}} once by hand with Setup.exe. Your sources, favorites and settings in `%APPDATA%\Zapline` are kept. If you use the portable zip, extract this version into a new folder and move the old folder's `data` folder into it. From then on, Zapline tells you when a new version is out and asks before downloading it.

**Windows SmartScreen.** Windows may say "Windows protected your PC" for a new download. Choose **More info**, then **Run anyway**.

**Checksums.** `SHA256SUMS.txt` lists the SHA-256 of the installer, the portable zip and the update packages. In PowerShell: `Get-FileHash .\Zapline-win-Setup.exe`.

**Privacy.** Zapline only contacts GitHub to check for new versions and sends nothing about you or your library.
