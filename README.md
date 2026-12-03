# Voice Changer — Linux port

A standalone Linux application for previewing and practising a feminine voice:
pitch, vocal-tract resonance, breathiness and intonation, with live monitoring,
pitch analysis and before/after comparison.

![Voice Changer running with a preset applied](docs/screenshot.png)

This is a **separate application** from the Windows `VoiceChanger` project. It
has its own solution, projects and packaging, and shares no build outputs or
Windows-only code with it. The DSP is a deliberate, audited copy of the original
algorithm (see [Relationship to the Windows app](#relationship-to-the-windows-app)).

---

## Features

- **Record** from the microphone, or **open** WAV / MP3 / FLAC / AIFF / OGG.
- **Play with effects** and **Play original** to A/B the same take.
- **Live monitor** — hear the processed voice through headphones as you speak.
- **Presets** that adapt to *your* measured speaking pitch:
  Natural, Androgynous (~165 Hz), Feminine (~200 Hz), Soft & breathy (~195 Hz),
  Bright (~225 Hz).
- **Continuous controls**: pitch (−12…+16 semitones), resonance (×0.50…×1.80),
  breathiness (0–100 %), intonation (×1.00…×1.80), output volume.
- **Pitch analysis** with a log-frequency contour plot and masculine /
  androgynous / feminine reference bands, live and after processing.
- **Export with effects** to a 16-bit WAV, or **save the original** take.
- A headless **`vcvoice`** command line tool for devices, analysis and offline
  rendering.

## Requirements

- A 64-bit Linux distribution (x64 or arm64).
- X11, or Wayland through XWayland. Avalonia 11 uses the X11 backend.
- Runtime libraries normally already present on a desktop install:
  - Avalonia/rendering: `libfontconfig1`, `libfreetype6`, `libx11-6`,
    `libice6`, `libsm6`, `libgl1`, `libxext6`, `libxrandr2`, `libxi6`,
    `libxcursor1`, `libx11-xcb1`, `libxkbcommon-x11-0`
  - Audio: `libasound2` (ALSA) and/or `libpulse0` (PulseAudio / PipeWire)
- The published bundle is **self-contained** — the .NET runtime and the
  miniaudio native library ship inside it. No system audio framework is
  installed by this app.

Debian/Ubuntu:

```bash
sudo apt install libfontconfig1 libfreetype6 libx11-6 libice6 libsm6 libgl1 \
  libxext6 libxrandr2 libxi6 libxcursor1 libx11-xcb1 libxkbcommon-x11-0 \
  libasound2 libpulse0
# on Ubuntu 24.04+ the ALSA package is named libasound2t64
# minimal/container/WSL images may need all of the above; a normal desktop
# install usually already has the X11 and Mesa packages
```

Fedora:

```bash
sudo dnf install fontconfig freetype libX11 libICE libSM mesa-libGL alsa-lib pulseaudio-libs
```

## Build and run from source

Requires the **.NET 10 SDK**.

```bash
dotnet run --project src/VoiceChanger.App
```

Open a file directly:

```bash
dotnet run --project src/VoiceChanger.App -- path/to/take.wav
```

Build everything:

```bash
dotnet build VoiceChanger.Linux.sln -c Release
```

## Publish a Linux bundle

On Linux (or WSL):

```bash
bash packaging/publish.sh              # linux-x64
bash packaging/publish.sh linux-arm64  # ARM64
```

(If the scripts already have the executable bit, `./packaging/publish.sh` works too.)

Cross-publish from Windows:

```powershell
.\packaging\publish.ps1
.\packaging\publish.ps1 -Rid linux-arm64
```

The result is `publish/<rid>/`:

```
publish/linux-x64/
├── app/                      self-contained desktop app (voice-changer)
├── cli/                      self-contained command line tool (vcvoice)
├── install.sh                per-user installer
├── VERSION                   bundle version
├── voice-changer.desktop
└── voice-changer.svg
```

Install for the current user (no root needed):

```bash
./publish/linux-x64/install.sh          # shows the license and asks to accept
./publish/linux-x64/install.sh --yes    # accept non-interactively
```

The installer prints the GPL notice (including the no-warranty / no-liability
statement) and requires you to type `yes` before it writes anything. Use
`--yes` for unattended installs; `--help` shows the options.

It also checks the version recorded in an existing installation. An older
version is upgraded in place; if the same or a newer version is already
installed, the installer says so and exits before the license prompt. Bundles
from before the version file existed are treated as older and upgraded.

This puts the app in `~/.local/share/voice-changer`, links `voice-changer` and
`vcvoice` into `~/.local/bin`, and adds a menu entry and icon. Override the
location with `PREFIX=/opt ./install.sh`.

## Command line

```bash
vcvoice devices
vcvoice analyse take.wav --preset feminine
vcvoice render take.wav out.wav --preset feminine
vcvoice monitor --preset soft
```

Options for `analyse`, `render` and `monitor`:

| Option | Meaning | Range |
| --- | --- | --- |
| `--preset` | `natural`, `androgynous`, `feminine`, `soft`, `bright` | |
| `--pitch` | pitch shift in semitones | −12 … 16 |
| `--resonance` | vocal-tract scale | 0.5 … 1.8 |
| `--breath` | breathiness | 0 … 1 |
| `--intonation` | melody widening | 1.0 … 1.8 |
| `--baseline` | speaking pitch used to resolve presets | Hz |

Explicit `--pitch`/`--resonance`/`--breath`/`--intonation` override the preset.

## How it works

The effect chain is the same four-stage design as the Windows app, at 44.1 kHz
mono float:

1. **Resonance** — a formant (spectral-envelope) warp, applied before pitch
   shifting while the original low voice still has dense harmonics.
2. **Pitch** — PSOLA with an intonation stage, so the pitch can move without
   moving the formants.
3. **Breathiness** — softened upper harmonics plus a little shaped noise, added
   after pitch shifting so grain repetition cannot turn it into a buzz.
4. **Peak limiter** — fixed look-ahead limiter to keep exports and monitoring
   from clipping.

Presets are not hard-coded semitone values. The app measures the speaker's
median F0 (from a recording, or from the live microphone over ~10 s) and computes
the shift that lands on the preset's target Hz. The fixed chain latency is
29 ms, which matters only for the monitor path and the playback playhead.

Audio I/O uses [SoundFlow](https://github.com/LSXPrime/SoundFlow) (MIT), which
bundles `libminiaudio.so` and talks to PulseAudio, PipeWire (through
PulseAudio) or ALSA. Decoding also goes through miniaudio, so no GStreamer or
FFmpeg installation is needed. WAV writing uses the portable `NAudio.Core`
package only — no WinMM/WASAPI.

## Relationship to the Windows app

- Separate solution (`VoiceChanger.Linux.sln`), three projects and its own
  packaging. The Windows app is not referenced, imported or modified.
- `src/VoiceChanger.Core/Audio/*.cs` is a **verbatim copy** of the Windows DSP
  files, still in namespace `VoiceChanger.Audio`. Keeping them byte-identical
  makes the port auditable:

  ```bash
  diff -r ../VoiceChanger/Audio src/VoiceChanger.Core/Audio
  ```

- Everything platform-specific is new: Avalonia UI (`src/VoiceChanger.App`) and
  SoundFlow device/file I/O (`src/VoiceChanger.Core/RealtimeAudio.cs`,
  `AudioFiles.cs`).

## Project layout

```
VoiceChanger.Linux.sln
VERSION                          release version (also compiled into the app)
Directory.Build.props            net10.0, nullable, implicit usings, version
src/VoiceChanger.Core/           DSP (copied) + presets, file I/O, realtime audio
src/VoiceChanger.App/            Avalonia desktop app
src/VoiceChanger.Cli/            vcvoice terminal tool
packaging/                       publish + install scripts, desktop entry, icon
docs/screenshot.png
```

## Testing status

The full UI and audio path has been exercised end-to-end, including on a real
Linux kernel under WSL2:

- **Windows**: same Avalonia app and SoundFlow backend — device enumeration,
  capture, playback, monitoring, presets, analysis, export and clean shutdown.
- **Ubuntu 26.04 under WSL2 / WSLg** (`linux-x64` bundle, kernel 6.18, WSLg
  1.0.79): CLI `devices`/`analyse`/`render` on real Linux (12.11 s render in
  0.52 s ≈ 23× real time, chain latency 29 ms), live `devices` enumeration
  through WSLg's PulseAudio server, and the GUI running under WSLg with
  preset switching (including recalculation from the measured 89 Hz baseline
  to +14.1 st / 200 Hz), playback through the RDP sink (confirmed as a
  `voice-changer` sink-input), microphone monitoring (confirmed as a
  source-output), the native GTK Open/Export dialogs, a GUI-exported WAV
  measuring 198 Hz median / 80 % feminine, and a clean shutdown with no
  lingering PulseAudio streams and no exceptions in the log.

Both `linux-x64` and `linux-arm64` bundles were compiled and inspected on this
machine, including the architecture of the bundled `libminiaudio.so` (ELF
x86-64 and ELF arm64 respectively). The self-contained bundle uses invariant
globalization, so it starts on minimal images without `libicu`.

**Not yet tested on bare-metal Linux audio hardware**: WSLg exposes virtual RDP
devices, so real ALSA/PipeWire device selection and latency on physical
hardware are still unverified. If a device does not appear, run
`vcvoice devices` to see what the audio backend enumerated.

## License

Voice Changer is free software: you can redistribute it and/or modify it under
the terms of the GNU General Public License as published by the Free Software
Foundation, either version 3 of the License, or (at your option) any later
version.

It is distributed in the hope that it will be useful, but **WITHOUT ANY
WARRANTY**; without even the implied warranty of MERCHANTABILITY or FITNESS FOR
A PARTICULAR PURPOSE. To the extent permitted by applicable law, the copyright
holders and authors accept **no liability** for any damages arising from the use
of, or inability to use, this program.

See [`LICENSE`](LICENSE) for the full text. The installer shows this notice and
requires you to accept it before installing.
