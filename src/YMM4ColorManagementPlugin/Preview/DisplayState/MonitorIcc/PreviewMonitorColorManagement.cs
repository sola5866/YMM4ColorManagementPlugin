// DisplayConfig で特定したソースの既定 ICC を優先し、取得できない場合は対象ウィンドウの GetICMProfile を試す。
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using YMM4ColorManagementPlugin.Preview.DisplayState;

namespace YMM4ColorManagementPlugin.Preview.DisplayState.MonitorIcc
{
    internal static class PreviewMonitorColorManagement
    {
        private const int CurrentUserScope = 1;
        private const int IccProfileType = 0;
        private const int NoProfileSubtype = 4;
        private const int StandardDisplayColorModeSubtype = 7;

        internal static MonitorColorProfileDescriptor? TryGetMonitorProfileForDisplay(
            IntPtr hwnd,
            PreviewDisplaySnapshot display)
            => TryGetCachedMonitorProfileForDisplay(hwnd, display, previous: null);

        internal static MonitorColorProfileDescriptor? TryGetCachedMonitorProfileForDisplay(
            IntPtr hwnd, PreviewDisplaySnapshot display, MonitorColorProfileDescriptor? previous)
        {
            ArgumentNullException.ThrowIfNull(display);
            if (hwnd == IntPtr.Zero)
            {
                return null;
            }

            try
            {
                var (path, querySource) = TryGetDisplayDefaultProfilePath(
                    display.AdapterLuid,
                    display.SourceId);
                return MonitorColorProfileDescriptor.Read(path, querySource, previous)
                    ?? MonitorColorProfileDescriptor.Read(
                        TryGetMonitorProfilePath(hwnd),
                        "GetICMProfile", previous);
            }
            catch
            {
                return null;
            }
        }

        private static (string? Path, string QuerySource) TryGetDisplayDefaultProfilePath(
            long adapterLuid,
            uint sourceId)
        {
            var luid = new DisplayLuid
            {
                LowPart = unchecked((uint)adapterLuid),
                HighPart = unchecked((int)(adapterLuid >> 32)),
            };
            try
            {
                var scopeResult = ColorProfileGetDisplayUserScope(luid, sourceId, out var activeScope);
                if (scopeResult < 0)
                {
                    return (null, "ColorProfileGetDisplayUserScope:unavailable");
                }

                var scope = activeScope;
                foreach (var subtype in new[] { StandardDisplayColorModeSubtype, NoProfileSubtype })
                {
                    IntPtr profileName = IntPtr.Zero;
                    try
                    {
                        var result = ColorProfileGetDisplayDefault(
                            scope,
                            luid,
                            sourceId,
                            IccProfileType,
                            subtype,
                            out profileName);
                        if (result >= 0 && profileName != IntPtr.Zero)
                        {
                            var path = Marshal.PtrToStringUni(profileName);
                            if (!string.IsNullOrWhiteSpace(path))
                            {
                                return (
                                    path,
                                    $"ColorProfileGetDisplayDefault:{ScopeName(scope)}");
                            }
                        }
                    }
                    finally
                    {
                        if (profileName != IntPtr.Zero)
                        {
                            _ = LocalFree(profileName);
                        }
                    }
                }
            }
            catch (DllNotFoundException)
            {
            }
            catch (EntryPointNotFoundException)
            {
            }
            catch (ExternalException)
            {
            }
            return (null, "ColorProfileGetDisplayDefault:unavailable");
        }

        private static string ScopeName(int scope) =>
            scope == CurrentUserScope ? "CurrentUser" : "SystemWide";

        private static string? TryGetMonitorProfilePath(IntPtr hwnd)
        {
            var hdc = GetDC(hwnd);
            if (hdc == IntPtr.Zero)
            {
                return null;
            }

            try
            {
                uint characterCount = 0;
                _ = GetICMProfile(hdc, ref characterCount, null);
                if (characterCount == 0)
                {
                    return null;
                }

                var path = new StringBuilder(checked((int)characterCount));
                if (!GetICMProfile(hdc, ref characterCount, path))
                {
                    return null;
                }

                var value = path.ToString();
                return File.Exists(value) ? value : null;
            }
            finally
            {
                _ = ReleaseDC(hwnd, hdc);
            }
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr GetDC(IntPtr hWnd);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

        [DllImport("gdi32.dll", EntryPoint = "GetICMProfileW", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetICMProfile(IntPtr hdc, ref uint lpcbName, StringBuilder? lpszFilename);

        [DllImport("Mscms.dll", CharSet = CharSet.Unicode)]
        private static extern int ColorProfileGetDisplayDefault(
            int scope,
            DisplayLuid targetAdapterId,
            uint sourceId,
            int profileType,
            int profileSubType,
            out IntPtr profileName);

        [DllImport("Mscms.dll")]
        private static extern int ColorProfileGetDisplayUserScope(
            DisplayLuid targetAdapterId,
            uint sourceId,
            out int scope);

        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr memory);

        [StructLayout(LayoutKind.Sequential)]
        private struct DisplayLuid
        {
            public uint LowPart;
            public int HighPart;
        }

    }
}
