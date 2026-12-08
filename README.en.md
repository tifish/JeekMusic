# Jeek Music

[简体中文](README.md) | English

A clean, restrained **Windows & Android local music player**: organize your library around the folders you choose, focus on bit-accurate playback that avoids unnecessary **SRC (Sample Rate Conversion)** and DSP interference, with zero tracking or telemetry. Built-in offline AI smart tags, peer-to-peer multi-device sync, and a native Windows MCP server.

**Download**: On Windows, click **[Download install.cmd](https://github.com/tifish/JeekMusic/releases/download/latest/install.cmd)** and run it to automatically install from the faster mirror (GitHub or Tencent CNB); on Android, click **[Download JeekMusic-android.apk](https://github.com/tifish/JeekMusic/releases/download/latest/JeekMusic-android.apk)** (more options under [Downloads & Updates](#downloads--updates)).

## Key Features

### Avoid SRC Resampling, Lossless & Transparent Output
- **Windows Shared Mode — Automatic Song Format Matching**: Automatically matches your Windows audio device's sample rate, effective bit depth, and channel layout to the playing track without locking the device or muting other apps — avoiding forced **SRC (Sample Rate Conversion)** from a fixed system mixer rate. Restores your original system audio configuration automatically on pause, stop, or exit.
- **Windows WASAPI Exclusive Mode**: Bypasses the Windows mixer completely and negotiates the track's native sample rate first (never silently upsamples just for higher bit depth; reopens the device on sample-rate changes rather than resampling for gapless playback).
- **Honest Output Chain Telemetry**: The playback bar displays `source sample rate → actual device sample rate`, shared/exclusive mode, and whether resampling is occurring. Click to inspect source vs. device sample rate, valid/container bit depth, and channel layout — never misrepresenting internal float streams as hardware bit depth.
- **Zero DSP Interference & Wide Format Support**: Desktop playback is powered by a custom audio-only LGPL `libmpv` build with gapless playback, sample-accurate CUE sheet transitions, 100% fixed software volume (directly controlling the hardware endpoint master volume), and support for FLAC, WAV, AIFF, APE, WMA, TAK, WV, ALAC, Opus, and more. On Android, the app performs no resampling or audio effects, outputs 24-bit audio as floating-point PCM without truncation, and supports low-power audio offload when the screen is off.

### Offline AI Smart Tags, Vocal Language Detection & Personal Learning
- **4-Dimension On-Device Audio Analysis**: Uses a local YAMNet model to classify **Workout / Non-Workout**, **Vocal / Instrumental**, **Classical / Non-Classical**, and **Calm / Non-Calm**, with combinable cross-dimension filters (e.g., *Calm + Instrumental* or *Workout + Chinese*) shared across all views.
- **Local Singing Language Detection**: Uses a local Whisper tiny multilingual model to identify **Chinese / English / Mixed** vocals directly from audio rather than guessing from track titles, with manual overrides synced across paired devices.
- **Personal Tag Learning**: Everyday manual corrections across the four dimensions serve as personal preference feedback. Windows can optionally train personal heads locally using CLAP and activate them automatically after independent validation. See [Personal Tag Learning](docs/personal-tag-learning.md) (in Chinese).
- **100% Local & Resource-Conscious**: No audio, playlists, or labels are ever uploaded. Desktop analysis runs at low priority and pauses during fullscreen apps; Android analyzes only while charging by default. **Analysis results computed on PC sync straight to your phone** so your phone doesn't have to burn battery repeating the work.

### Unified Windows & Android Experience with Account-Free P2P Sync
- **Identical Library Rules Across Platforms**: Windows and Android share the same parsing, artist splitting, Pinyin sorting, CUE splitting, and smart-tag rules — your library behaves identically on both desktop and phone.
- **Native Peer-to-Peer Sync (No Cloud Account or Relay)**: Pair via QR code with TLS certificate pinning; supports on-demand LAN auto-discovery, optional external port-forwarding QR connections, multiple PCs/phones, and personal-data sync groups. See [Device Music Sync](docs/lan-sync.md) (in Chinese).
- **Files and Personal Data Move Together**:
  - Incremental two-way file sync with automatic recovery backups before overwrite or deletion. When only embedded covers or lyrics change, unchanged audio bytes are reused automatically instead of re-transferring entire lossless files. Supports Wi-Fi-only sync and Syncthing compatibility (`.stfolder` / `.stignore`).
  - Playlists, pinned artists, smart-tag results, manual corrections, and per-track lyric offsets merge automatically.

### Built for Real-World & Multilingual Local Libraries
- **Folder-First Design**: Browse multiple local directories, external drives/USB storage (playlist entries stay intact when unplugged and restore when reconnected), and Android SD cards side by side. On Windows, opening external audio files plays them in a session-only temporary folder without polluting your library.
- **Chinese & Multilingual Polish**: Automatically repairs garbled Chinese tags (GBK stored as Latin-1), groups artists by A–Z Pinyin index, and supports **Pinyin initial search** (e.g. `zjl` for 周杰伦) plus natural numeric sorting.
- **Smart Artist Splitting & Filename Inference**: Splits multi-artist tags (`A/B`, `A feat. B`, `A、B`, etc.) with a customizable exception list (preloaded with bands like `AC/DC`); infers artist and title from filenames (`Artist - Title`) when tags are missing; splits whole-album CUE sheets into individual tracks.
- **Thoughtful Everyday Details**: Pin favorite artists to the sidebar/tab bar and sync them across devices; supports sidecar `.lrc`, embedded lyrics, bilingual lyrics, per-track offset, mini player, and desktop lyrics. Optional batch cover/lyric fetching is off by default; embedding into audio files preserves non-target tags, avoids implicit ID3 version upgrades, and preserves original file modification times.

### Native Built-in MCP Server (Windows)
- Both development and production Windows releases ship with the same standard MCP server (`JeekMusic.exe --mcp`) — connect any MCP-capable AI client out of the box.
- Reuses the client's production services for natural-language library search, playback control, queue and playlist management, smart-tag/language filtering and edits, audio output switching, and sync diagnostics. See the [Windows MCP Guide](desktop/docs/mcp.md) (in Chinese).

### Restrained, Lightweight & Zero Tracking
- **Explicitly Excluded**: No accounts, no ads, no listening statistics or telemetry, and no EQs, artificial sound effects, or flashy animated backgrounds.
- **Offline by Default**: Online lyrics and cover fetching are disabled by default; update checks can be turned off at any time.
- **Portable & No Runtime Setup**: Official Windows releases are compiled with Avalonia + Native AOT — unzip and run with no .NET installation required, supporting a self-contained portable data layout.

## Screenshots

Android:

<p>
<img src="mobile/fastlane/metadata/android/en-US/images/phoneScreenshots/1.png" width="200">
<img src="mobile/fastlane/metadata/android/en-US/images/phoneScreenshots/2.png" width="200">
<img src="mobile/fastlane/metadata/android/en-US/images/phoneScreenshots/3.png" width="200">
<img src="mobile/fastlane/metadata/android/en-US/images/phoneScreenshots/4.png" width="200">
</p>

## Downloads & Updates

- **Windows x64 (One-Click Installer, Recommended)**: Click **[Download install.cmd](https://github.com/tifish/JeekMusic/releases/download/latest/install.cmd)** (GitHub) and double-click to run. It automatically benchmarks GitHub and Tencent CNB, downloads from the faster mirror with SHA-256 verification, installs to `%LOCALAPPDATA%\Programs\JeekMusic`, creates shortcuts, and launches Jeek Music — no .NET installation required. Re-running updates in place while preserving your `data/` folder.
- **Windows x64 (Manual Portable ZIP)**: Or download `JeekMusic-desktop-win-x64.zip` from [GitHub Releases](https://github.com/tifish/JeekMusic/releases/tag/latest) (or [Tencent CNB Mirror](https://cnb.cool/tifish-dev/JeekMusic/-/releases/tag/latest)), extract to a writable directory, and run `JeekMusic.exe`. The client checks for updates daily by default, or manually under *Settings → About*.
- **Android**: Download `JeekMusic-android.apk` from [GitHub Releases](https://github.com/tifish/JeekMusic/releases/tag/latest) (or [Tencent CNB Mirror](https://cnb.cool/tifish-dev/JeekMusic/-/releases/tag/latest)), or check for updates inside the app.

## Repository Layout

| Directory | Contents | Status |
|---|---|---|
| [`desktop/`](desktop/) | Desktop client (Windows, Avalonia + .NET / Native AOT), including the [Desktop README](desktop/README.md) and [MCP Guide](desktop/docs/mcp.md) | 1.0 released — see [Releases](https://github.com/tifish/JeekMusic/releases?q=desktop-v1.0) |
| [`mobile/`](mobile/) | Mobile client (Android, Kotlin + Jetpack Compose): standalone Gradle project with its own [Mobile README](mobile/README.md), docs (`mobile/docs/`), dev tools (`mobile/tools/`), and store metadata (`mobile/fastlane/`) | 1.0 released — see [Releases](https://github.com/tifish/JeekMusic/releases) |
| [`shared/`](shared/) | Shared Pinyin tables, sync contracts, and cross-platform test cases | Actively maintained |

Windows and Android are built, tested, and released independently via GitHub Actions.

For Windows development builds, double-click `build-and-run.cmd` in the repository root to build and launch `bin/JeekMusic.exe`. See [Desktop Development & Verification](desktop/README.md#开发与验证) for directory layout and data migration details.

## License

[MIT](LICENSE)
