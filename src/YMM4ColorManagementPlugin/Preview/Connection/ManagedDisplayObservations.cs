using YMM4ColorManagementPlugin.Preview.Planning;
using YMM4ColorManagementPlugin.Preview.Planning.Routes;
using YMM4ColorManagementPlugin.Preview.DisplayState;
using YMM4ColorManagementPlugin.Preview.Presentation;

namespace YMM4ColorManagementPlugin.Preview.Connection
{
    // 中核から観測更新を指示されても、Windows・DXGI・ICC の観測はこの DLL で行う。
    internal sealed class ManagedDisplayObservations
    {
        private readonly WindowsDisplaySnapshotProvider snapshots = new();

        internal static PreviewDisplayFeature Create() => new ManagedDisplayObservations().Resolve;

        private object? Resolve(string operation) => operation switch
        {
            "latest" => (Func<nint, object>)(window => snapshots.ReadLatest(window)),
            "observe" => (Func<nint, bool, object>)((window, force) => snapshots.Observe(window, force)),
            "register" => (Action<nint>)snapshots.Register,
            "invalidate" => (Action)snapshots.Invalidate,
            "remove" => (Action<nint>)snapshots.Remove,
            "describe" => (PreviewDisplayFactsRead)Describe,
            "frame-planner" => ManagedPreviewPlanning.Resolve,
            "create-presentation" => ManagedPresentationSlot.Create,
            "presentation-refresh" => ManagedPresentationRefresh.Select,
            "presentation-target" => ManagedPresentationPolicy.Decide,
            _ => null,
        };

        private static ((nint, string, long, uint, uint, int, int, uint, uint, string, string),
            (bool, bool, bool, bool, bool, bool, bool), (double?, string, double?, double?, double?, string),
            (System.Numerics.Vector2?, System.Numerics.Vector2?, System.Numerics.Vector2?, System.Numerics.Vector2?, string),
            (object, string, string, string, Func<byte[]>)?, long, System.Globalization.NumberFormatInfo, string) Describe(object key)
        {
            var accepted = (WindowsDisplayObservation)key;
            var display = accepted.Snapshot;
            var profile = accepted.MonitorProfile;
            return ((display.WindowHwnd, display.DisplayDeviceName, display.AdapterLuid, display.SourceId,
                    display.TargetId, (int)display.ActiveMode, (int)display.ActiveColorMode, display.ColorEncoding,
                    display.BitsPerColorChannel, display.GenerationKey, display.Reason),
                (display.AdvancedColorSupported, display.AdvancedColorActive, display.AdvancedColorLimitedByPolicy,
                    display.HdrSupported, display.HdrUserEnabled, display.WideColorSupported, display.WideColorUserEnabled),
                (display.SdrWhiteLevelNits, display.SdrWhiteLevelReason, display.MinLuminanceNits, display.MaxLuminanceNits,
                    display.MaxFullFrameLuminanceNits, display.DisplayLuminanceReason),
                (display.RedPrimary, display.GreenPrimary, display.BluePrimary, display.WhitePoint, display.DisplayChromaticityReason),
                profile is null ? null : (profile, profile.Path, profile.QuerySource, profile.GenerationKey, profile.CopyBytes),
                accepted.InvalidationRevision, accepted.NumberFormat, ManagedDisplayRoute.From(display.ActiveMode));
        }
    }
}
