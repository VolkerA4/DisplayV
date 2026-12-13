# Display V — development log

A custom Xbox Game Bar widget (UWP, C# + XAML, Game Bar SDK 7.3) for HDR, Auto HDR, SDR
brightness, refresh rate, resolution and projection mode. Built from the Audio V project.

## Architecture

- **Widget (UWP):** `DisplayWidget.xaml/.cs`, `Styles.xaml` (Audio V's styles with the keys renamed
  `Widget*`, plus `WidgetToggleStyle` for the HDR / Auto HDR / All Displays tiles), `Converters.cs`.
  Registered with Game Bar in `Package.appxmanifest` (`Type="Standard"`, 316 x 300 default size).
- **Helper (full trust, net48):** `DisplayVHelper/`. `Displays.cs` (CCD + GDI mode calls),
  `AutoHdr.cs` (registry), `NativeMethods.cs` (interop), `Program.cs` (AppService `DisplayVService`
  requests: `snapshot`, `setHdr`, `setAutoHdr`, `setSdr`, `setMode`, `setProjection`).
- **Bridge:** `DisplayBridge.cs`, Audio V's self-healing bridge. Snapshots time out after 4 s;
  changes get 15 s because a mode or HDR switch re-syncs the screen.

## History

### First version (2026-12-12)
- Layout from the sketch: Display selector; HDR / Auto HDR / All Displays tiles; SDR slider; Refresh rate,
  Resolution and Projection selectors.
- All Displays defaults to off (HDR on the main display only). It and the selected display are saved in
  local settings.
- Polling every 2 s while shown (no change notifications yet); the mode list is fetched every 5th
  poll, after a change, and when another display is picked.
- Verified on the dev laptop (one HDR OLED panel, build 26200): the helper reads HDR on, Auto HDR
  on, SDR level, 14 resolutions at 60/120 Hz and "PC screen only"; a snapshot takes ~60 ms
  including JIT. The SDR setter accepts a write of the current value.

### Auto HDR fix (2026-12-12)
- The Auto HDR button changed nothing that Settings or Game Bar could see. A Process Monitor trace of
  Game Bar's own toggle showed it writes the same `DirectXUserGlobalSettings` value, but each
  process was seeing a different copy: packaged full-trust processes get their HKCU writes
  virtualized into a private per-package hive. DisplayV's helper was only ever changing its own copy.
- Fix: `desktop6:RegistryWriteVirtualization` disabled plus the `unvirtualizedResources` capability,
  so the helper writes the real value. Enabling also sets `SwapEffectUpgradeEnable=1`
  ("Optimizations for windowed games"), as Game Bar does.
- Verified: toggling Auto HDR in DisplayV now shows in Settings, and the real registry value
  matches.
- Debugging note: the Claude desktop app is packaged too, so registry reads from its shells are
  virtualized the same way. Read the real value through a process started by WMI
  (`Win32_Process.Create`), which runs outside any package.

### All Displays follows Game Bar (2026-12-12)
- Two Process Monitor traces of Game Bar's "main monitor only / all monitors" HDR option showed it
  stores nothing (no registry or file write); switching to main only simply turned HDR off on the
  MSI monitor. Its option reflects which displays have HDR on.
- DisplayV now does the same: while HDR is on and two or more displays support it, the All Displays
  tile is read from the displays (on when a non-main display has HDR on). The saved choice is only
  used while HDR is off everywhere.
- Verified: switching the scope in either widget shows the same state in the other.

### Layout and settings (2026-12-13)
- Every row shares one three-column grid, so the dropdowns and the SDR track start at the Auto HDR
  tile's left edge. Labels: "SDR Bright.", "Refresh Rate"; Resolution now sits above Refresh Rate.
- Settings panel: setting `XboxGameBarWidget.SettingsSupported = true` at runtime gives the widget Game Bar's title-bar gear,
  which raises `SettingsClicked` and toggles an in-widget panel of checkboxes (one per control).
  Hidden keys are saved in local settings (`HiddenElements`). Hidden rows collapse, the first shown
  row moves to the top, and shown tiles shift left to keep the column alignment. Outside Game Bar a
  gear button at the bottom opens the same panel.
- Verified standalone through UI Automation: hiding Auto HDR moves All Displays into its column, and
  ticking it again restores the layout. In Game Bar the title-bar gear opens the panel too. (A bare
  `<SettingsSupported>true</SettingsSupported>` in the manifest is ignored; the documented manifest
  form needs a separate settings widget, so the runtime property is the simpler route.)

- Settings list: the three HDR tiles are now one "HDR Controls" option (old per-tile keys are dropped
  on load); "SDR Brightness"; "Projection Mode" (settings only; the widget label stays "Projection"). Ticked checkboxes use the tile blue. Hover tooltips removed.

- Scale row under Refresh Rate (and a "Scale" settings option). The helper uses the undocumented
  DPI-scale device info calls on the display *source*: get returns min/current/max as steps from the
  recommended scale over 100/125/150/175/200/225/250/300/350/400/450/500%. Read back 175% with 200%
  recommended on the laptop, matching Windows' saved per-monitor value (-1 step). Verified: changing scale from the widget
  and setting it back both work.

- Verified by hand: changing resolution and refresh rate, and projection with a second display,
  all work from the widget.

- SDR Brightness and Scale are hidden by default (used only until the hidden list is first saved).

- Settings changes are staged: ticking boxes changes nothing until Done, or until the Game Bar gear
  closes the panel, which applies the same way (there's no Cancel). Applying measures the content
  and resizes the widget (`TryResizeWindowAsync`, width kept) to exactly fit the shown controls,
  status line excluded. The earlier version that set `MinWindowSize` left Game Bar remembering the
  raised minimum, so the widget now resets it to the manifest's value on launch (verified). Minimum height is now
  56: the smallest row (32px dropdowns and slider) plus the 24px page padding.
- Verified standalone through UI Automation: changes apply on Done. Verified in Game Bar: Done
  resizes the widget to fit.

- Opening the settings menu resizes the widget to show the whole list plus Done; closing it always
  resizes back to the shown controls (verified in Game Bar). Done is a plain grey button again.

## Open items

- SDR slider on a laptop's built-in panel: Windows may tie SDR brightness to the panel brightness
  there; check it moves anything.
- Rotated (portrait) displays: modes are listed as Windows reports them, untested.
- No packaging certificate yet (`signing\` is empty).
