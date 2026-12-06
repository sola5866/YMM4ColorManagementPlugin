using System.Runtime.InteropServices;
using YMM4ColorManagementPlugin.Preview.Diagnostics;
using YMM4ColorManagementPlugin.Preview.DisplayState;

namespace YMM4ColorManagementPlugin.Preview.DisplayState.DisplayConfig
{
    internal static class WindowsDisplayConfigResolver
    {
        private const uint QdcOnlyActivePaths = 0x00000002;
        private const uint DisplayConfigDeviceInfoGetSourceName = 1;
        private const uint DisplayConfigDeviceInfoGetTargetName = 2;
        private const uint DisplayConfigDeviceInfoGetAdvancedColorInfo2 = 15;
        private const uint DisplayConfigDeviceInfoGetSdrWhiteLevel = 11;
        private const int ErrorSuccess = 0;
        private const int ErrorInsufficientBuffer = 122;
        private const uint MonitorDefaultToNearest = 2;
        private const int CchDeviceName = 32;

        public static PreviewDisplaySnapshot Resolve(IntPtr hwnd)
        {
            var started = WindowsDisplayPerformanceDiagnostics.StartTimestamp();
            var succeeded = false;
            try
            {
                var result = ResolveCore(hwnd);
                succeeded = result.ActiveMode != PreviewDisplayModeKind.Unknown;
                return result;
            }
            finally
            {
                WindowsDisplayPerformanceDiagnostics.Record(
                    "display-config-query",
                    started,
                    succeeded);
            }
        }

        private static PreviewDisplaySnapshot ResolveCore(IntPtr hwnd)
        {
            if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22621))
            {
                return PreviewDisplaySnapshot.Unknown(hwnd, "windows-11-22h2-required");
            }

            if (hwnd == IntPtr.Zero)
            {
                return PreviewDisplaySnapshot.Unknown(hwnd, "preview-hwnd-unavailable");
            }

            try
            {
                if (!TryGetPrimaryDisplayDeviceName(hwnd, out var displayDeviceName, out var monitor, out var displayReason))
                {
                    return PreviewDisplaySnapshot.Unknown(hwnd, displayReason);
                }

                if (!TryGetActivePaths(out var paths, out var queryReason))
                {
                    return PreviewDisplaySnapshot.Unknown(hwnd, queryReason);
                }

                var sourceNames = new string[paths.Length];
                for (var index = 0; index < paths.Length; index++)
                {
                    var path = paths[index];
                    var sourceName = new DisplayConfigSourceDeviceName
                    {
                        Header = CreateHeader(DisplayConfigDeviceInfoGetSourceName, path.SourceInfo.AdapterId, path.SourceInfo.Id, Marshal.SizeOf<DisplayConfigSourceDeviceName>()),
                        ViewGdiDeviceName = string.Empty,
                    };
                    var sourceStatus = DisplayConfigGetSourceName(ref sourceName);
                    if (sourceStatus != ErrorSuccess)
                    {
                        return PreviewDisplaySnapshot.Unknown(hwnd, $"displayconfig-source-name-failed-{sourceStatus}");
                    }

                    sourceNames[index] = sourceName.ViewGdiDeviceName;
                }
                var selectedIndex = FindUniqueSourceIndex(sourceNames, displayDeviceName);
                if (selectedIndex < 0)
                {
                    return PreviewDisplaySnapshot.Unknown(hwnd, selectedIndex == -2
                        ? "displayconfig-path-ambiguous" : "displayconfig-path-not-found");
                }

                {
                    var path = paths[selectedIndex];
                    var targetName = new DisplayConfigTargetDeviceName
                    {
                        Header = CreateHeader(DisplayConfigDeviceInfoGetTargetName, path.TargetInfo.AdapterId,
                            path.TargetInfo.Id, Marshal.SizeOf<DisplayConfigTargetDeviceName>()),
                        MonitorFriendlyDeviceName = string.Empty,
                        MonitorDevicePath = string.Empty,
                    };
                    var targetStatus = DisplayConfigGetTargetName(ref targetName);
                    var advanced = new DisplayConfigGetAdvancedColorInfo2
                    {
                        Header = CreateHeader(DisplayConfigDeviceInfoGetAdvancedColorInfo2, path.TargetInfo.AdapterId, path.TargetInfo.Id, Marshal.SizeOf<DisplayConfigGetAdvancedColorInfo2>()),
                    };
                    var status = QueryAdvancedColorInfo2(ref advanced);
                    if (status != ErrorSuccess)
                    {
                        return PreviewDisplaySnapshot.Unknown(hwnd, $"advanced-color-info-2-failed-{status}");
                    }

                    double? sdrWhiteLevelNits = null;
                    var sdrWhiteLevelReason = "not-hdr-display";
                    if (advanced.ActiveColorMode == (int)PreviewAdvancedColorMode.Hdr)
                    {
                        var sdrWhite = new DisplayConfigSdrWhiteLevel
                        {
                            Header = CreateHeader(DisplayConfigDeviceInfoGetSdrWhiteLevel, path.TargetInfo.AdapterId, path.TargetInfo.Id, Marshal.SizeOf<DisplayConfigSdrWhiteLevel>()),
                        };
                        var whiteStatus = QuerySdrWhiteLevel(ref sdrWhite);
                        if (whiteStatus == ErrorSuccess
                            && TryConvertSdrWhiteLevelToNits(sdrWhite.SdrWhiteLevel, out var whiteNits))
                        {
                            sdrWhiteLevelNits = whiteNits;
                            sdrWhiteLevelReason = "displayconfig-sdr-white-level";
                        }
                        else
                        {
                            sdrWhiteLevelReason = whiteStatus == ErrorSuccess
                                ? "displayconfig-sdr-white-level-invalid"
                                : $"displayconfig-sdr-white-level-failed-{whiteStatus}";
                        }
                    }

                    var identity = targetStatus == ErrorSuccess && !string.IsNullOrWhiteSpace(targetName.MonitorDevicePath)
                        ? new PreviewDisplayTargetIdentity(monitor, displayDeviceName,
                        ToInt64(path.SourceInfo.AdapterId), path.SourceInfo.Id,
                        ToInt64(path.TargetInfo.AdapterId), path.TargetInfo.Id,
                        targetName.MonitorDevicePath, CreateTopologyKey(paths)) : null;
                    var identityReason = identity is not null ? "displayconfig-target-correlated"
                        : $"displayconfig-target-name-unavailable-{targetStatus}";
                    var snapshot = PreviewDisplayModeClassifier.Classify(
                        hwnd,
                        displayDeviceName,
                        ToInt64(path.TargetInfo.AdapterId),
                        path.SourceInfo.Id,
                        path.TargetInfo.Id,
                        advanced.Value,
                        advanced.ColorEncoding,
                        advanced.BitsPerColorChannel,
                        advanced.ActiveColorMode,
                        sdrWhiteLevelNits,
                        sdrWhiteLevelReason);
                    return snapshot with
                    {
                        TargetIdentity = identity,
                        TargetIdentityReason = identityReason,
                        GenerationKey = snapshot.GenerationKey + "|" + identityReason + "|" + identity?.GenerationKey,
                    };
                }
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or TypeLoadException or MarshalDirectiveException)
            {
                return PreviewDisplaySnapshot.Unknown(hwnd, "displayconfig-interop-unavailable-" + ex.GetType().Name);
            }
            catch (Exception ex)
            {
                return PreviewDisplaySnapshot.Unknown(hwnd, "displayconfig-error-" + ex.GetType().Name);
            }
        }

        // 複製表示では一つのソースに複数の表示先が対応することがあるため、一意に絞れる場合だけ採用する。
        internal static int FindUniqueSourceIndex(IReadOnlyList<string> names, string displayDeviceName)
        {
            if (string.IsNullOrWhiteSpace(displayDeviceName))
            {
                return -1;
            }

            var selected = -1;
            for (var index = 0; index < names.Count; index++)
            {
                if (!string.Equals(names[index], displayDeviceName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (selected >= 0)
                {
                    return -2;
                }

                selected = index;
            }
            return selected;
        }

        private static string CreateTopologyKey(IEnumerable<DisplayConfigPathInfo> paths) => string.Join(";",
            paths.Select(path => string.Join(",", ToInt64(path.SourceInfo.AdapterId), path.SourceInfo.Id,
                path.SourceInfo.ModeInfoIdx, path.SourceInfo.StatusFlags,
                ToInt64(path.TargetInfo.AdapterId), path.TargetInfo.Id, path.TargetInfo.ModeInfoIdx,
                path.TargetInfo.OutputTechnology, path.TargetInfo.Rotation, path.TargetInfo.Scaling,
                path.TargetInfo.RefreshRate.Numerator, path.TargetInfo.RefreshRate.Denominator,
                path.TargetInfo.ScanLineOrdering, path.TargetInfo.TargetAvailable, path.TargetInfo.StatusFlags, path.Flags))
                .OrderBy(value => value, StringComparer.Ordinal));

        internal static int TargetDeviceNameSize => Marshal.SizeOf<DisplayConfigTargetDeviceName>();

        internal static PreviewDisplayInteropLayout GetInteropLayout() => new(
            Marshal.SizeOf<DisplayConfigLuid>(),
            Marshal.SizeOf<DisplayConfigDeviceInfoHeader>(),
            Marshal.SizeOf<DisplayConfigPathSourceInfo>(),
            Marshal.SizeOf<DisplayConfigPathTargetInfo>(),
            Marshal.SizeOf<DisplayConfigPathInfo>(),
            Marshal.SizeOf<DisplayConfigModeInfo>(),
            Marshal.SizeOf<DisplayConfigSourceDeviceName>(),
            Marshal.SizeOf<DisplayConfigGetAdvancedColorInfo2>(),
            Marshal.SizeOf<DisplayConfigSdrWhiteLevel>());

        internal static bool TryConvertSdrWhiteLevelToNits(uint rawValue, out double nits)
        {
            nits = rawValue / 1000d * 80d;
            return double.IsFinite(nits) && nits > 0 && nits <= 10000;
        }

        private static bool TryGetActivePaths(out DisplayConfigPathInfo[] paths, out string reason)
        {
            for (var attempt = 0; attempt < 3; attempt++)
            {
                var status = GetDisplayConfigBufferSizes(QdcOnlyActivePaths, out var pathCount, out var modeCount);
                if (status != ErrorSuccess)
                {
                    paths = [];
                    reason = $"displayconfig-buffer-size-failed-{status}";
                    return false;
                }

                var pathBuffer = new DisplayConfigPathInfo[checked((int)pathCount)];
                var modeBuffer = new DisplayConfigModeInfo[checked((int)modeCount)];
                status = QueryDisplayConfig(
                    QdcOnlyActivePaths,
                    ref pathCount,
                    pathBuffer,
                    ref modeCount,
                    modeBuffer,
                    IntPtr.Zero);
                if (status == ErrorInsufficientBuffer)
                {
                    continue;
                }

                if (status != ErrorSuccess)
                {
                    paths = [];
                    reason = $"query-displayconfig-failed-{status}";
                    return false;
                }

                paths = pathBuffer.AsSpan(0, checked((int)pathCount)).ToArray();
                reason = "ok";
                return true;
            }

            paths = [];
            reason = "query-displayconfig-retry-exhausted";
            return false;
        }

        private static bool TryGetPrimaryDisplayDeviceName(IntPtr hwnd, out string displayDeviceName, out IntPtr monitorHandle, out string reason)
        {
            monitorHandle = IntPtr.Zero;
            if (!GetWindowRect(hwnd, out var windowRect))
            {
                displayDeviceName = "";
                reason = "preview-window-rect-unavailable";
                return false;
            }

            IntPtr bestMonitor = IntPtr.Zero;
            long bestArea = 0;
            MonitorEnumProc callback = (IntPtr monitor, IntPtr ignoredHdc, ref NativeRect monitorRect, IntPtr ignoredData) =>
            {
                var area = IntersectionArea(windowRect, monitorRect);
                if (area > bestArea)
                {
                    bestArea = area;
                    bestMonitor = monitor;
                }
                return true;
            };
            _ = EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, callback, IntPtr.Zero);
            if (bestMonitor == IntPtr.Zero)
            {
                bestMonitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
            }

            if (bestMonitor == IntPtr.Zero)
            {
                displayDeviceName = "";
                reason = "preview-monitor-unavailable";
                return false;
            }

            var monitorInfo = new MonitorInfoEx
            {
                Size = (uint)Marshal.SizeOf<MonitorInfoEx>(),
                DeviceName = "",
            };
            if (!GetMonitorInfo(bestMonitor, ref monitorInfo) || string.IsNullOrWhiteSpace(monitorInfo.DeviceName))
            {
                displayDeviceName = "";
                reason = "preview-monitor-device-name-unavailable";
                return false;
            }

            displayDeviceName = monitorInfo.DeviceName.TrimEnd('\0');
            monitorHandle = bestMonitor;
            reason = "ok";
            GC.KeepAlive(callback);
            return true;
        }

        private static long IntersectionArea(NativeRect a, NativeRect b)
        {
            var width = Math.Max(0L, Math.Min(a.Right, b.Right) - Math.Max(a.Left, b.Left));
            var height = Math.Max(0L, Math.Min(a.Bottom, b.Bottom) - Math.Max(a.Top, b.Top));
            return width * height;
        }

        private static DisplayConfigDeviceInfoHeader CreateHeader(uint type, DisplayConfigLuid adapterId, uint id, int size) => new()
        {
            Type = type,
            Size = checked((uint)size),
            AdapterId = adapterId,
            Id = id,
        };

        private static long ToInt64(DisplayConfigLuid value) => ((long)value.HighPart << 32) | value.LowPart;

        [DllImport("user32.dll")]
        private static extern int GetDisplayConfigBufferSizes(uint flags, out uint numPathArrayElements, out uint numModeInfoArrayElements);

        [DllImport("user32.dll")]
        private static extern int QueryDisplayConfig(
            uint flags,
            ref uint numPathArrayElements,
            [Out] DisplayConfigPathInfo[] pathInfoArray,
            ref uint numModeInfoArrayElements,
            [Out] DisplayConfigModeInfo[] modeInfoArray,
            IntPtr currentTopologyId);

        [DllImport("user32.dll", EntryPoint = "DisplayConfigGetDeviceInfo")]
        private static extern int DisplayConfigGetSourceName(ref DisplayConfigSourceDeviceName requestPacket);

        [DllImport("user32.dll", EntryPoint = "DisplayConfigGetDeviceInfo")]
        private static extern int DisplayConfigGetTargetName(ref DisplayConfigTargetDeviceName requestPacket);

        [DllImport("user32.dll", EntryPoint = "DisplayConfigGetDeviceInfo")]
        private static extern int QueryAdvancedColorInfo2(ref DisplayConfigGetAdvancedColorInfo2 requestPacket);

        [DllImport("user32.dll", EntryPoint = "DisplayConfigGetDeviceInfo")]
        private static extern int QuerySdrWhiteLevel(ref DisplayConfigSdrWhiteLevel requestPacket);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetWindowRect(IntPtr hwnd, out NativeRect rect);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clipRect, MonitorEnumProc callback, IntPtr data);

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetMonitorInfoW")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfoEx monitorInfo);

        private delegate bool MonitorEnumProc(IntPtr monitor, IntPtr hdc, ref NativeRect monitorRect, IntPtr data);

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeRect
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct MonitorInfoEx
        {
            public uint Size;
            public NativeRect Monitor;
            public NativeRect Work;
            public uint Flags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = CchDeviceName)]
            public string DeviceName;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DisplayConfigLuid
        {
            public uint LowPart;
            public int HighPart;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DisplayConfigRational
        {
            public uint Numerator;
            public uint Denominator;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DisplayConfigPathSourceInfo
        {
            public DisplayConfigLuid AdapterId;
            public uint Id;
            public uint ModeInfoIdx;
            public uint StatusFlags;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DisplayConfigPathTargetInfo
        {
            public DisplayConfigLuid AdapterId;
            public uint Id;
            public uint ModeInfoIdx;
            public uint OutputTechnology;
            public uint Rotation;
            public uint Scaling;
            public DisplayConfigRational RefreshRate;
            public uint ScanLineOrdering;
            public int TargetAvailable;
            public uint StatusFlags;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DisplayConfigPathInfo
        {
            public DisplayConfigPathSourceInfo SourceInfo;
            public DisplayConfigPathTargetInfo TargetInfo;
            public uint Flags;
        }

        [StructLayout(LayoutKind.Explicit, Size = 48)]
        private struct DisplayConfigModeInfoUnion
        {
            [FieldOffset(0)]
            public ulong PixelRate;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DisplayConfigModeInfo
        {
            public uint InfoType;
            public uint Id;
            public DisplayConfigLuid AdapterId;
            public DisplayConfigModeInfoUnion ModeInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DisplayConfigDeviceInfoHeader
        {
            public uint Type;
            public uint Size;
            public DisplayConfigLuid AdapterId;
            public uint Id;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct DisplayConfigSourceDeviceName
        {
            public DisplayConfigDeviceInfoHeader Header;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = CchDeviceName)]
            public string ViewGdiDeviceName;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct DisplayConfigTargetDeviceName
        {
            public DisplayConfigDeviceInfoHeader Header;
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
        private struct DisplayConfigGetAdvancedColorInfo2
        {
            public DisplayConfigDeviceInfoHeader Header;
            public uint Value;
            public uint ColorEncoding;
            public uint BitsPerColorChannel;
            public int ActiveColorMode;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DisplayConfigSdrWhiteLevel
        {
            public DisplayConfigDeviceInfoHeader Header;
            public uint SdrWhiteLevel;
        }
    }
}
