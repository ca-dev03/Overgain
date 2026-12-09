# Overgain

Windows tool that boosts speaker and microphone volume beyond the device limit, with a 10-band EQ,
live metering and dynamics (noise gate, auto level, compressor, limiter) — without virtual audio
devices. Processing runs inside Equalizer APO (bundled, GPL v2, see `engine-setup/NOTICE.txt`)
through Overgain's own VST2 plugin; the app is a tray-resident control panel.

**Website:** [overgain.ca-dev.workers.dev](https://overgain.ca-dev.workers.dev)  
**Download:** [latest release](https://github.com/ca-dev03/Overgain/releases/latest) (`OvergainSetup.exe`,
Windows 10/11 64-bit). Windows may warn that the publisher is unknown (the setup is not code-signed
yet): choose "More info" → "Run anyway".

Free and open source. If it helps you, you can support development at
[buymeacoffee.com/cadev](https://buymeacoffee.com/cadev).

## License

Overgain is free software under the **GNU General Public License v3.0** (`LICENSE`): you may use,
study, change and share it, including commercially, as long as anything you distribute that is
based on it is released under the same licence with its source.

The bundled Equalizer APO and the `engine-setup/` helper built from its sources are GPL v2 or later
(`engine-setup/eapo/License.txt`, `engine-setup/NOTICE.txt`).

**Name and logo.** "Overgain" and the Overgain logo identify this project and are not licensed
under the GPL. Forks and redistributed modified versions must use a different name and logo.

## Build

Requires the .NET 10 SDK and Visual Studio C++ build tools (x64).

```powershell
plugin\build.bat          # OvergainDyn.dll + test_host.exe (plugin\build\test_host.exe runs the signal checks)
engine-setup\build.bat    # eapo-devices.exe
dotnet build -c Release   # the app
.\build-setup.ps1         # dist\OvergainSetup.exe (self-contained, installs itself)
```
