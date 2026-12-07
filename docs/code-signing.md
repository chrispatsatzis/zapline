# Code signing policy

Zapline's public preview is unsigned. SignPath Foundation is the planned provider for signing the Windows installer. Windows will show the certificate's publisher once the project has been approved and has published a signed installer.

The repository maintainer, [Christos Patsatzis](https://github.com/chrispatsatzis), maintains the source and build scripts and reviews contributions. As release approver, he will check the GitHub Actions run and approve the installer in SignPath. Maintainers with repository or signing access must use multi-factor authentication.

Zapline makes network requests to play content and retrieve guide data or artwork for the sources you add. The Windows preview asks before downloading the playback engine from its upstream publishers. Your library and settings are stored locally. Zapline has no telemetry service.

## Release workflow

The [Windows release build](../.github/workflows/windows-release.yml) runs on a GitHub-hosted Windows runner. Run it from `main` with the release version to produce the installer and portable ZIP. Its default run builds and uploads the unsigned artifacts.

After the SignPath project is approved:

1. Connect the Zapline repository as the trusted GitHub source. Add the [setup artifact configuration](../scripts/signpath-setup.xml) and a release signing policy with manual approval.
2. Set `SIGNPATH_API_TOKEN` as a GitHub Actions secret. Set `SIGNPATH_ORGANIZATION_ID`, `SIGNPATH_PROJECT_SLUG`, `SIGNPATH_RELEASE_POLICY_SLUG`, and `SIGNPATH_SETUP_CONFIG_SLUG` as Actions variables using the values from the SignPath project.
3. Run **Windows release build** with **Submit the installer to SignPath for manual approval** enabled. Review the build in GitHub and approve the signing request in SignPath.
4. Download the verified release artifact and publish it with the matching source tag. The workflow checks the timestamped Authenticode signature and writes SHA-256 checksums after signing. The portable ZIP is independently shipped as an unsigned archive.

The first signing configuration covers only `Zapline-win-Setup.exe`. Signing Zapline's application EXE inside the installer and portable ZIP requires a signing step before Velopack packs them.

## Applying to SignPath

[Open the SignPath Foundation application](https://signpath.org/apply.html) and use the maintainer's preferred contact address. The submission can describe Zapline as follows:

> Zapline is a GPL-3.0-or-later IPTV player for Windows. Users add their own M3U playlist or Xtream account and can use XMLTV for programme listings. We're requesting Authenticode signing for our Velopack x64 Setup EXE. The repository and build scripts are public. The Windows release workflow builds on GitHub-hosted runners and supports manually approved SignPath requests. The installer asks on first launch before downloading hash-pinned playback libraries directly from their upstream publishers.

- Source and README: [chrispatsatzis/zapline](https://github.com/chrispatsatzis/zapline)
- Current installer: [Zapline Windows preview](https://github.com/chrispatsatzis/zapline/releases/latest)
- License: [GPL-3.0-or-later](../LICENSE)
