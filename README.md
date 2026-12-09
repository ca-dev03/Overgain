<p align="center">
  <img src="site/assets/logo.svg" width="96" height="96" alt="Overgain logo">
</p>

<h1 align="center">Overgain</h1>

<p align="center">
  Volume booster for Windows: speaker and microphone above 100%, with EQ and dynamics.<br>
  No virtual audio devices — your default devices stay as they are.
</p>

<p align="center">
  <a href="https://github.com/ca-dev03/Overgain/releases/latest"><img alt="Latest release" src="https://img.shields.io/github/v/release/ca-dev03/Overgain?label=release&color=8ccfff"></a>
  <a href="https://github.com/ca-dev03/Overgain/actions/workflows/build.yml"><img alt="Build" src="https://github.com/ca-dev03/Overgain/actions/workflows/build.yml/badge.svg"></a>
  <a href="LICENSE"><img alt="License: GPL-3.0" src="https://img.shields.io/badge/license-GPL--3.0-3d7ee6"></a>
  <img alt="Windows 10/11 64-bit" src="https://img.shields.io/badge/Windows-10%20%7C%2011%20x64-555">
</p>

<p align="center">
  <a href="https://github.com/ca-dev03/Overgain/releases/latest"><b>Download</b></a> ·
  <a href="https://overgain.ca-dev.workers.dev">Website</a> ·
  <a href="https://buymeacoffee.com/cadev">Support the project</a>
</p>

<p align="center">
  <img src="site/assets/dashboard.png" width="860" alt="Overgain dashboard: output and input boost gauges with live level graphs">
</p>

## Features

- **Boost past the device limit** — up to +30 dB on the speaker and the microphone, shown as
  perceived loudness (+10 dB ≈ 2×).
- **10-band EQ** per side, with the live spectrum behind the curve.
- **Dynamics** — noise gate, auto level, compressor and limiter, each drawn as a line on the
  live level graph so you can see what it acts on.
- **Mic monitoring** — hear your own microphone through the selected output.
- **Tray first** — a quick panel for both boosts and the on/off switch; the full window only
  when you need it.
- **12 languages** and **4 colour themes**.

<table>
  <tr>
    <td><img src="site/assets/eq.png" alt="EQ page"></td>
    <td><img src="site/assets/dynamics.png" alt="Dynamics page"></td>
  </tr>
</table>

## How it works

The audio is processed inside [Equalizer APO](https://sourceforge.net/projects/equalizerapo/),
which runs in the Windows audio service, through Overgain's own VST2 plugin. Overgain bundles and
installs Equalizer APO for you and attaches it only to the devices you pick. Because nothing is
routed through a virtual device, games, calls and other apps keep using your real speaker and
microphone.

## Install

Download `OvergainSetup.exe` from the [latest release](https://github.com/ca-dev03/Overgain/releases/latest)
and run it. The setup is not code-signed yet, so Windows may show "Windows protected your PC":
choose **More info → Run anyway**. Installing asks for administrator rights.

## Build

Requires the .NET 10 SDK and the Visual Studio C++ build tools (x64).

```powershell
plugin\build.bat              # OvergainDyn.dll + test_host.exe (plugin\build\test_host.exe runs the signal checks)
engine-setup\build.bat        # eapo-devices.exe
dotnet build src -c Release   # the app -> bin\Release\net10.0-windows\Overgain.exe
.\build-setup.ps1             # dist\OvergainSetup.exe (self-contained, installs itself)
```

| Folder | Contents |
|---|---|
| `src/` | The app: C# host, `ui/` (WebView2 window), `lang/` (host strings) |
| `plugin/` | The VST2 plugin that does the processing (C++) |
| `engine-setup/` | Equalizer APO files and the device registration helper |
| `site/` | The website |
| `update-server/` | Optional update manifest worker |

## License

Overgain is free software under the **GNU General Public License v3.0** ([LICENSE](LICENSE)): you
may use, study, change and share it, including commercially, as long as anything you distribute
that is based on it is released under the same licence with its source.

The bundled Equalizer APO and the `engine-setup/` helper built from its sources are GPL v2 or later
(`engine-setup/eapo/License.txt`, `engine-setup/NOTICE.txt`).

**Name and logo.** "Overgain" and the Overgain logo identify this project and are not licensed
under the GPL. Forks and redistributed modified versions must use a different name and logo.
