# Display V

A display settings widget for Xbox Game Bar, built on the same design as Audio V.

<img src="docs/screenshot.png" alt="Display V widget in Xbox Game Bar" width="280">

## Features

- **Display selector.** Picks the display the SDR, refresh rate and resolution controls apply to.
  Starts on the main display.
- **HDR** switch.
- **Auto HDR** switch (the Windows Auto HDR setting for DirectX games; games started afterwards
  pick it up).
- **All Displays** switch. Off (grey, the default): HDR is turned on for the main display only and
  off on the others. On (blue): HDR is turned on for every display that supports it. Flipping it
  while HDR is on applies the new choice straight away.
- **SDR** slider: SDR content brightness in HDR mode (the same 0-100 scale as Settings). Enabled
  while the selected display is in HDR.
- **Refresh rate** and **Resolution** selectors for the selected display. A new resolution keeps the
  current refresh rate when it can, otherwise it takes the highest one available.
- **Scale** selector for the selected display, with the same steps Settings offers (the
  recommended one is marked).
- **Projection** selector: PC screen only, Duplicate, Extend, Second screen only (the Win+P modes).
  Disabled when only one display is connected.
- **Choose what's shown.** The settings gear in the widget's Game Bar title bar opens a list of the
  controls (the three HDR tiles are one "HDR Controls" option); untick any you don't use and press Done.
  Rows close up, the widget resizes to fit, and the choice is saved. SDR Brightness and Scale start hidden.
- **Idle when hidden.** It polls every 2 s only while Game Bar is open or the widget is pinned.

## Requirements

- Windows 10 version 2004 (build 19041) or newer, or Windows 11, 64-bit
- Xbox Game Bar (press <kbd>Win</kbd>+<kbd>G</kbd>)

## Building from source

You need Visual Studio with the **Universal Windows Platform development** workload, the Windows
SDK (10.0.26100) and the .NET SDK (the helper targets .NET Framework 4.8).

```powershell
.\build-and-deploy.ps1
```

This builds a Debug copy and registers it. After redeploying, Game Bar shows "Something went wrong
with this widget"; click **Restart** on it.

`package.ps1` makes a signed Release package in `dist\` like Audio V's. It needs
`signing\DisplayV.pfx`, `signing\DisplayV.cer` and `signing\password.txt` (a self-signed
code-signing certificate whose subject matches the `Publisher` in `Package.appxmanifest`).

## How it works

- **The widget** (`DisplayWidget.xaml`, `Styles.xaml`), a UWP app registered with Game Bar through
  the `microsoft.gameBarUIExtension` extension in `Package.appxmanifest`.
- **A helper** (`DisplayVHelper/`), a .NET Framework program started through `runFullTrust`. It runs
  as the current user (no administrator rights) and does the display work:
  - HDR: `DisplayConfigSetDeviceInfo` with `SET_HDR_STATE` (Windows 11 24H2+), falling back to
    `SET_ADVANCED_COLOR_STATE` on older builds.
  - SDR brightness: read with `GET_SDR_WHITE_LEVEL`; set with the undocumented device info type
    `0xFFFFFFEE`, which is what Settings uses.
  - Auto HDR: the `AutoHDREnable` entry in `HKCU\Software\Microsoft\DirectX\UserGpuPreferences`
    (there is no API for it).
  - Resolution and refresh rate: `EnumDisplaySettingsEx` / `ChangeDisplaySettingsEx`.
  - Scale: the undocumented device info types `0xFFFFFFFD` (get) and `0xFFFFFFFC` (set) that
    Settings uses, which count in steps from the display's recommended scale.
  - Projection: `SetDisplayConfig` with the `SDC_TOPOLOGY_*` flags.

They talk over an in-process App Service (`DisplayBridge.cs`) that restarts the helper if it dies
or hangs. `DisplayVHelper.exe --dump` prints what the helper sees, for debugging.
