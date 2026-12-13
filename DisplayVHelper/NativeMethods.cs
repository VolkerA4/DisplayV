using System;
using System.Runtime.InteropServices;

namespace DisplayVHelper
{
    // user32 display configuration (CCD) and GDI display mode interop.
    internal static class NativeMethods
    {
        public const int ErrorSuccess = 0;

        // QueryDisplayConfig flags
        public const uint QdcAllPaths = 0x1;
        public const uint QdcOnlyActivePaths = 0x2;
        public const uint QdcDatabaseCurrent = 0x4;

        // SetDisplayConfig flags
        public const uint SdcApply = 0x80;

        // Topologies (the Win+P projection modes), shared by QueryDisplayConfig and SetDisplayConfig.
        public const uint TopologyInternal = 0x1; // PC screen only
        public const uint TopologyClone = 0x2;    // Duplicate
        public const uint TopologyExtend = 0x4;   // Extend
        public const uint TopologyExternal = 0x8; // Second screen only

        public const uint OutputTechnologyInternal = 0x80000000;

        // DISPLAYCONFIG_DEVICE_INFO_TYPE
        public const uint GetSourceName = 1;
        public const uint GetTargetName = 2;
        public const uint GetAdvancedColorInfo = 9;
        public const uint SetAdvancedColorState = 10;
        public const uint GetSdrWhiteLevel = 11;
        public const uint GetAdvancedColorInfo2 = 15; // Windows 11 24H2+
        public const uint SetHdrState = 16;           // Windows 11 24H2+
        // Undocumented: what Settings uses for the "SDR content brightness" slider.
        public const uint SetSdrWhiteLevel = 0xFFFFFFEE;
        // Undocumented: what Settings uses for "Scale". Both take a display *source* and count in steps
        // relative to the display's recommended scale.
        public const uint GetDpiScale = 0xFFFFFFFD;
        public const uint SetDpiScale = 0xFFFFFFFC;

        [StructLayout(LayoutKind.Sequential)]
        public struct LUID
        {
            public uint LowPart;
            public int HighPart;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct Rational
        {
            public uint Numerator;
            public uint Denominator;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct PathSourceInfo
        {
            public LUID AdapterId;
            public uint Id;
            public uint ModeInfoIdx;
            public uint StatusFlags;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct PathTargetInfo
        {
            public LUID AdapterId;
            public uint Id;
            public uint ModeInfoIdx;
            public uint OutputTechnology;
            public uint Rotation;
            public uint Scaling;
            public Rational RefreshRate;
            public uint ScanLineOrdering;
            public int TargetAvailable;
            public uint StatusFlags;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct PathInfo
        {
            public PathSourceInfo SourceInfo;
            public PathTargetInfo TargetInfo;
            public uint Flags;
        }

        // Only needed as a buffer for QueryDisplayConfig: the 48-byte mode union is kept opaque.
        [StructLayout(LayoutKind.Sequential)]
        public struct ModeInfo
        {
            public uint InfoType;
            public uint Id;
            public LUID AdapterId;
            public ulong U0, U1, U2, U3, U4, U5;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct DeviceInfoHeader
        {
            public uint Type;
            public uint Size;
            public LUID AdapterId;
            public uint Id;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct SourceDeviceName
        {
            public DeviceInfoHeader Header;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
            public string ViewGdiDeviceName;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct TargetDeviceName
        {
            public DeviceInfoHeader Header;
            public uint Flags;
            public uint OutputTechnology;
            public ushort EdidManufactureId;
            public ushort EdidProductCodeId;
            public uint ConnectorInstance;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
            public string MonitorFriendlyDeviceName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            public string MonitorDevicePath;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct AdvancedColorInfo
        {
            public DeviceInfoHeader Header;
            public uint Value; // bit 0 supported, bit 1 enabled
            public uint ColorEncoding;
            public uint BitsPerColorChannel;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct AdvancedColorInfo2
        {
            public DeviceInfoHeader Header;
            public uint Value; // bit 4 HDR supported, bit 5 HDR user enabled
            public uint ColorEncoding;
            public uint BitsPerColorChannel;
            public uint ActiveColorMode;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct SetValue
        {
            public DeviceInfoHeader Header;
            public uint Value; // bit 0: enable
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct SdrWhiteLevel
        {
            public DeviceInfoHeader Header;
            public uint Level; // 1000 = 80 nits
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct SetSdrWhiteLevelInfo
        {
            public DeviceInfoHeader Header;
            public uint Level;
            public byte FinalValue;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct DpiScaleInfo
        {
            public DeviceInfoHeader Header;
            public int MinStep;     // steps below recommended (negative or 0)
            public int CurrentStep; // current scale, in steps from recommended
            public int MaxStep;     // steps above recommended
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct DpiScaleSet
        {
            public DeviceInfoHeader Header;
            public int Step; // steps from recommended
        }

        [DllImport("user32.dll")]
        public static extern int GetDisplayConfigBufferSizes(uint flags, out uint numPathArrayElements, out uint numModeInfoArrayElements);

        [DllImport("user32.dll")]
        public static extern int QueryDisplayConfig(uint flags, ref uint numPathArrayElements, [Out] PathInfo[] pathArray,
            ref uint numModeInfoArrayElements, [Out] ModeInfo[] modeInfoArray, IntPtr currentTopologyId);

        [DllImport("user32.dll")]
        public static extern int QueryDisplayConfig(uint flags, ref uint numPathArrayElements, [Out] PathInfo[] pathArray,
            ref uint numModeInfoArrayElements, [Out] ModeInfo[] modeInfoArray, out uint currentTopologyId);

        [DllImport("user32.dll")]
        public static extern int SetDisplayConfig(uint numPathArrayElements, IntPtr pathArray, uint numModeInfoArrayElements, IntPtr modeInfoArray, uint flags);

        [DllImport("user32.dll")] public static extern int DisplayConfigGetDeviceInfo(ref SourceDeviceName info);
        [DllImport("user32.dll")] public static extern int DisplayConfigGetDeviceInfo(ref TargetDeviceName info);
        [DllImport("user32.dll")] public static extern int DisplayConfigGetDeviceInfo(ref AdvancedColorInfo info);
        [DllImport("user32.dll")] public static extern int DisplayConfigGetDeviceInfo(ref AdvancedColorInfo2 info);
        [DllImport("user32.dll")] public static extern int DisplayConfigGetDeviceInfo(ref SdrWhiteLevel info);
        [DllImport("user32.dll")] public static extern int DisplayConfigSetDeviceInfo(ref SetValue info);
        [DllImport("user32.dll")] public static extern int DisplayConfigSetDeviceInfo(ref SetSdrWhiteLevelInfo info);
        [DllImport("user32.dll")] public static extern int DisplayConfigGetDeviceInfo(ref DpiScaleInfo info);
        [DllImport("user32.dll")] public static extern int DisplayConfigSetDeviceInfo(ref DpiScaleSet info);

        // ---- GDI display modes ----

        public const int EnumCurrentSettings = -1;
        public const uint DmPelsWidth = 0x80000;
        public const uint DmPelsHeight = 0x100000;
        public const uint DmDisplayFrequency = 0x400000;
        public const uint CdsUpdateRegistry = 0x1;
        public const int DispChangeSuccessful = 0;
        public const uint DisplayDevicePrimaryDevice = 0x4;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct DevMode
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
            public string DeviceName;
            public ushort SpecVersion;
            public ushort DriverVersion;
            public ushort Size;
            public ushort DriverExtra;
            public uint Fields;
            public int PositionX;
            public int PositionY;
            public uint DisplayOrientation;
            public uint DisplayFixedOutput;
            public short Color;
            public short Duplex;
            public short YResolution;
            public short TTOption;
            public short Collate;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
            public string FormName;
            public ushort LogPixels;
            public uint BitsPerPel;
            public uint PelsWidth;
            public uint PelsHeight;
            public uint DisplayFlags;
            public uint DisplayFrequency;
            public uint IcmMethod;
            public uint IcmIntent;
            public uint MediaType;
            public uint DitherType;
            public uint Reserved1;
            public uint Reserved2;
            public uint PanningWidth;
            public uint PanningHeight;

            public static DevMode Create() => new DevMode { Size = (ushort)Marshal.SizeOf(typeof(DevMode)) };
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct DisplayDevice
        {
            public uint Cb;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
            public string DeviceName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            public string DeviceString;
            public uint StateFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            public string DeviceID;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            public string DeviceKey;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern bool EnumDisplaySettingsEx(string deviceName, int modeNum, ref DevMode devMode, uint flags);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern int ChangeDisplaySettingsEx(string deviceName, ref DevMode devMode, IntPtr hwnd, uint flags, IntPtr param);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern bool EnumDisplayDevices(string device, uint devNum, ref DisplayDevice displayDevice, uint flags);
    }
}
