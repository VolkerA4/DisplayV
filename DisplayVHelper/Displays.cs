using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.InteropServices;
using static DisplayVHelper.NativeMethods;

namespace DisplayVHelper
{
    internal sealed class DisplayInfo
    {
        public string Id;      // monitor device path: stable while the monitor stays connected
        public string Name;
        public string GdiName; // \\.\DISPLAYn, for the GDI mode calls
        public bool IsPrimary;
        public bool HdrSupported;
        public bool HdrOn;
        public int SdrPercent = -1; // the Settings "SDR content brightness" value, -1 when unknown
        public int ScalePercent = -1;    // current display scale, -1 when unknown
        public int ScaleRecommended = -1;
        public int[] ScaleOptions = new int[0];
        public LUID AdapterId;
        public uint TargetId;
        public LUID SourceAdapterId;   // scale belongs to the source (the desktop image), not the monitor
        public uint SourceId;
    }

    internal struct DisplayMode
    {
        public int Width;
        public int Height;
        public int Frequency;
    }

    // Active displays and their HDR, SDR brightness, mode and projection settings, through the display
    // configuration (CCD) API. Every call re-reads the configuration, so nothing goes stale.
    internal static class Displays
    {
        // SDR white level units: 1000 = 80 nits. Settings' 0-100 slider maps to 80-480 nits.
        private const int SdrMinNits = 80;
        private const int SdrNitsPerStep = 4;

        public static bool TryList(out List<DisplayInfo> displays, out string error)
        {
            displays = new List<DisplayInfo>();
            if (!TryGetPaths(QdcOnlyActivePaths, out var paths, out error)) return false;

            foreach (var path in paths)
            {
                var d = new DisplayInfo
                {
                    AdapterId = path.TargetInfo.AdapterId, TargetId = path.TargetInfo.Id,
                    SourceAdapterId = path.SourceInfo.AdapterId, SourceId = path.SourceInfo.Id
                };

                var source = new SourceDeviceName();
                source.Header = Header(GetSourceName, path.SourceInfo.AdapterId, path.SourceInfo.Id, Marshal.SizeOf(source));
                if (DisplayConfigGetDeviceInfo(ref source) != ErrorSuccess) continue;
                d.GdiName = source.ViewGdiDeviceName;

                var target = new TargetDeviceName();
                target.Header = Header(GetTargetName, d.AdapterId, d.TargetId, Marshal.SizeOf(target));
                bool named = DisplayConfigGetDeviceInfo(ref target) == ErrorSuccess;
                d.Id = named && !string.IsNullOrEmpty(target.MonitorDevicePath)
                    ? target.MonitorDevicePath
                    : d.GdiName + "#" + d.TargetId;
                d.Name = named && !string.IsNullOrWhiteSpace(target.MonitorFriendlyDeviceName)
                    ? target.MonitorFriendlyDeviceName.Trim()
                    : named && target.OutputTechnology == OutputTechnologyInternal ? "Built-in display" : "Display";

                var current = DevMode.Create();
                if (EnumDisplaySettingsEx(d.GdiName, EnumCurrentSettings, ref current, 0))
                {
                    d.IsPrimary = current.PositionX == 0 && current.PositionY == 0;
                }

                ReadHdr(d);
                ReadSdr(d);
                ReadScale(d);
                displays.Add(d);
            }

            // The same name twice (two identical monitors, or a duplicated screen): tell them apart by number.
            foreach (var group in displays.GroupBy(x => x.Name).Where(g => g.Count() > 1))
            {
                foreach (var d in group) d.Name += " (" + DisplayNumber(d.GdiName) + ")";
            }
            displays.Sort((a, b) => a.IsPrimary != b.IsPrimary ? (a.IsPrimary ? -1 : 1) : string.CompareOrdinal(a.GdiName, b.GdiName));
            return true;
        }

        public static DisplayInfo Find(string id, out string error)
        {
            error = null;
            if (!TryList(out var displays, out error)) return null;
            var d = displays.Find(x => x.Id == id);
            if (d == null) error = "Display not found";
            return d;
        }

        private static string DisplayNumber(string gdiName)
        {
            const string prefix = @"\\.\DISPLAY";
            return gdiName != null && gdiName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? gdiName.Substring(prefix.Length) : "?";
        }

        private static DeviceInfoHeader Header(uint type, LUID adapter, uint id, int size) =>
            new DeviceInfoHeader { Type = type, Size = (uint)size, AdapterId = adapter, Id = id };

        private static bool TryGetPaths(uint flags, out PathInfo[] paths, out string error)
        {
            paths = new PathInfo[0];
            error = null;
            // The configuration can change between the size query and the read; retry when it does.
            for (int attempt = 0; attempt < 3; attempt++)
            {
                int rc = GetDisplayConfigBufferSizes(flags, out uint numPaths, out uint numModes);
                if (rc != ErrorSuccess)
                {
                    error = Win32Message(rc);
                    return false;
                }
                var pathArray = new PathInfo[numPaths];
                var modeArray = new ModeInfo[numModes];
                rc = QueryDisplayConfig(flags, ref numPaths, pathArray, ref numModes, modeArray, IntPtr.Zero);
                if (rc == ErrorSuccess)
                {
                    paths = pathArray.Take((int)numPaths).ToArray();
                    return true;
                }
                if (rc != 122) // ERROR_INSUFFICIENT_BUFFER
                {
                    error = Win32Message(rc);
                    return false;
                }
            }
            error = "Display configuration kept changing";
            return false;
        }

        // ---- HDR ----

        private static void ReadHdr(DisplayInfo d)
        {
            // Windows 11 24H2+ reports HDR separately from other advanced color modes.
            var info2 = new AdvancedColorInfo2();
            info2.Header = Header(GetAdvancedColorInfo2, d.AdapterId, d.TargetId, Marshal.SizeOf(info2));
            if (DisplayConfigGetDeviceInfo(ref info2) == ErrorSuccess)
            {
                d.HdrSupported = (info2.Value & 0x10) != 0;
                d.HdrOn = (info2.Value & 0x20) != 0;
                return;
            }

            var info = new AdvancedColorInfo();
            info.Header = Header(GetAdvancedColorInfo, d.AdapterId, d.TargetId, Marshal.SizeOf(info));
            if (DisplayConfigGetDeviceInfo(ref info) == ErrorSuccess)
            {
                d.HdrSupported = (info.Value & 0x1) != 0;
                d.HdrOn = (info.Value & 0x2) != 0;
            }
        }

        public static bool TrySetHdr(DisplayInfo d, bool on, out string error)
        {
            error = null;
            var set = new SetValue { Value = on ? 1u : 0u };
            set.Header = Header(SetHdrState, d.AdapterId, d.TargetId, Marshal.SizeOf(set));
            if (DisplayConfigSetDeviceInfo(ref set) == ErrorSuccess) return true;

            set.Header.Type = SetAdvancedColorState; // before 24H2
            int rc = DisplayConfigSetDeviceInfo(ref set);
            if (rc == ErrorSuccess) return true;
            error = "Couldn't change HDR: " + Win32Message(rc);
            return false;
        }

        // ---- SDR content brightness ----

        private static void ReadSdr(DisplayInfo d)
        {
            var level = new SdrWhiteLevel();
            level.Header = Header(GetSdrWhiteLevel, d.AdapterId, d.TargetId, Marshal.SizeOf(level));
            if (DisplayConfigGetDeviceInfo(ref level) != ErrorSuccess || level.Level == 0) return;

            double nits = level.Level * 80.0 / 1000.0;
            d.SdrPercent = Math.Max(0, Math.Min(100, (int)Math.Round((nits - SdrMinNits) / SdrNitsPerStep)));
        }

        public static bool TrySetSdr(DisplayInfo d, int percent, out string error)
        {
            error = null;
            percent = Math.Max(0, Math.Min(100, percent));
            int nits = SdrMinNits + percent * SdrNitsPerStep;
            var set = new SetSdrWhiteLevelInfo { Level = (uint)(nits * 1000 / 80), FinalValue = 1 };
            set.Header = Header(SetSdrWhiteLevel, d.AdapterId, d.TargetId, Marshal.SizeOf(set));
            int rc = DisplayConfigSetDeviceInfo(ref set);
            if (rc == ErrorSuccess) return true;
            error = "Couldn't change SDR brightness: " + Win32Message(rc);
            return false;
        }

        // ---- Scale ----

        // The scale steps Settings offers; the calls count in steps from the recommended one.
        private static readonly int[] ScaleSteps = { 100, 125, 150, 175, 200, 225, 250, 300, 350, 400, 450, 500 };

        private static void ReadScale(DisplayInfo d)
        {
            var info = new DpiScaleInfo();
            info.Header = Header(GetDpiScale, d.SourceAdapterId, d.SourceId, Marshal.SizeOf(info));
            if (DisplayConfigGetDeviceInfo(ref info) != ErrorSuccess) return;

            // The lowest offered scale is always 100%, so the recommended step sits -MinStep above it.
            int recommended = -info.MinStep;
            int highest = Math.Min(ScaleSteps.Length - 1, recommended + info.MaxStep);
            int current = recommended + info.CurrentStep;
            if (recommended < 0 || recommended >= ScaleSteps.Length || current < 0 || current > highest) return;

            d.ScaleRecommended = ScaleSteps[recommended];
            d.ScalePercent = ScaleSteps[current];
            d.ScaleOptions = ScaleSteps.Take(highest + 1).ToArray();
        }

        public static bool TrySetScale(DisplayInfo d, int percent, out string error)
        {
            error = null;
            int target = Array.IndexOf(ScaleSteps, percent);
            int recommended = Array.IndexOf(ScaleSteps, d.ScaleRecommended);
            if (target < 0 || recommended < 0 || !d.ScaleOptions.Contains(percent))
            {
                error = "That scale isn't available for this display";
                return false;
            }

            var set = new DpiScaleSet { Step = target - recommended };
            set.Header = Header(SetDpiScale, d.SourceAdapterId, d.SourceId, Marshal.SizeOf(set));
            int rc = DisplayConfigSetDeviceInfo(ref set);
            if (rc == ErrorSuccess) return true;
            error = "Couldn't change scale: " + Win32Message(rc);
            return false;
        }

        // ---- Resolution and refresh rate ----

        public static bool TryGetModes(DisplayInfo d, out List<DisplayMode> modes, out DisplayMode current, out string error)
        {
            modes = new List<DisplayMode>();
            current = default;
            error = null;

            var cur = DevMode.Create();
            if (!EnumDisplaySettingsEx(d.GdiName, EnumCurrentSettings, ref cur, 0))
            {
                error = "Couldn't read the display mode";
                return false;
            }
            current = new DisplayMode { Width = (int)cur.PelsWidth, Height = (int)cur.PelsHeight, Frequency = (int)cur.DisplayFrequency };

            var seen = new HashSet<long>();
            var mode = DevMode.Create();
            for (int i = 0; EnumDisplaySettingsEx(d.GdiName, i, ref mode, 0); i++)
            {
                // Same colour depth only: other depths repeat the same resolutions.
                if (mode.BitsPerPel != cur.BitsPerPel) continue;
                long key = ((long)mode.PelsWidth << 40) | ((long)mode.PelsHeight << 20) | mode.DisplayFrequency;
                if (!seen.Add(key)) continue;
                modes.Add(new DisplayMode { Width = (int)mode.PelsWidth, Height = (int)mode.PelsHeight, Frequency = (int)mode.DisplayFrequency });
            }
            if (!seen.Contains(((long)cur.PelsWidth << 40) | ((long)cur.PelsHeight << 20) | cur.DisplayFrequency))
            {
                modes.Add(current);
            }
            return true;
        }

        public static bool TrySetMode(DisplayInfo d, int width, int height, int frequency, out string error)
        {
            error = null;
            var mode = DevMode.Create();
            mode.PelsWidth = (uint)width;
            mode.PelsHeight = (uint)height;
            mode.DisplayFrequency = (uint)frequency;
            mode.Fields = DmPelsWidth | DmPelsHeight | DmDisplayFrequency;
            int rc = ChangeDisplaySettingsEx(d.GdiName, ref mode, IntPtr.Zero, CdsUpdateRegistry, IntPtr.Zero);
            if (rc == DispChangeSuccessful) return true;
            error = "Couldn't change the display mode (" + rc + ")";
            return false;
        }

        // ---- Projection (Win+P) ----

        // topology is 0 when Windows doesn't report one (for example a custom arrangement).
        public static bool TryGetProjection(out uint topology, out int connected, out string error)
        {
            topology = 0;
            connected = 0;
            error = null;

            if (TryGetPaths(QdcAllPaths, out var all, out error))
            {
                connected = all.Where(p => p.TargetInfo.TargetAvailable != 0)
                               .Select(p => ((long)p.TargetInfo.AdapterId.HighPart << 32 | p.TargetInfo.AdapterId.LowPart, p.TargetInfo.Id))
                               .Distinct()
                               .Count();
            }
            else
            {
                return false;
            }

            if (GetDisplayConfigBufferSizes(QdcDatabaseCurrent, out uint numPaths, out uint numModes) == ErrorSuccess)
            {
                var paths = new PathInfo[numPaths];
                var modes = new ModeInfo[numModes];
                if (QueryDisplayConfig(QdcDatabaseCurrent, ref numPaths, paths, ref numModes, modes, out uint current) == ErrorSuccess)
                {
                    topology = current;
                }
            }
            return true;
        }

        public static bool TrySetProjection(uint topology, out string error)
        {
            error = null;
            int rc = SetDisplayConfig(0, IntPtr.Zero, 0, IntPtr.Zero, SdcApply | topology);
            if (rc == ErrorSuccess) return true;
            error = "Couldn't change projection: " + Win32Message(rc);
            return false;
        }

        private static string Win32Message(int code) => new Win32Exception(code).Message;
    }
}
