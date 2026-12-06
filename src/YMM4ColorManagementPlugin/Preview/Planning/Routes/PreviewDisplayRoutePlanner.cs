// 表示観測から提示経路と画素形式を選び、描画先の識別子と表示パラメーターの世代を別々に組み立てる。
using YMM4ColorManagementPlugin.Preview.DisplayState;
using YMM4ColorManagementPlugin.Preview.DisplayState.MonitorIcc;

namespace YMM4ColorManagementPlugin.Preview.Planning.Routes
{
    internal static class PreviewDisplayRoutePlanner
    {
        internal static PreviewDisplayRouteDecision Resolve(WindowsDisplayObservation observation)
            => Resolve(observation.Snapshot, observation.MonitorProfile, observation.NumberFormat, observation.ManagedRoute) with
            {
                Planner = observation.Planner,
                PlanObservation = observation.PlanObservation
            };

        internal static PreviewDisplayRouteDecision Resolve(
            PreviewDisplaySnapshot snapshot,
            MonitorColorProfileDescriptor? monitorProfile = null)
            => Resolve(snapshot, monitorProfile, System.Globalization.CultureInfo.CurrentCulture.NumberFormat);

        private static PreviewDisplayRouteDecision Resolve(
            PreviewDisplaySnapshot snapshot,
            MonitorColorProfileDescriptor? monitorProfile,
            IFormatProvider numberFormat, string? integratedRoute = null)
        {
            var route = integratedRoute switch
            {
                "sdr-icc" => PreviewDisplayRouteKind.MonitorIccSdrIcc,
                "sdr-acm-scrgb" => PreviewDisplayRouteKind.SdrAcmScRgb,
                "hdr-scrgb" => PreviewDisplayRouteKind.HdrScRgb,
                null => snapshot.ActiveMode switch
                {
                    PreviewDisplayModeKind.MonitorIccSdr => PreviewDisplayRouteKind.MonitorIccSdrIcc,
                    PreviewDisplayModeKind.SdrAcm => PreviewDisplayRouteKind.SdrAcmScRgb,
                    PreviewDisplayModeKind.Hdr => PreviewDisplayRouteKind.HdrScRgb,
                    _ => PreviewDisplayRouteKind.Unavailable,
                },
                _ => PreviewDisplayRouteKind.Unavailable,
            };
            var fp16 = route is PreviewDisplayRouteKind.SdrAcmScRgb
                or PreviewDisplayRouteKind.HdrScRgb;
            var parameters = new PreviewDisplayRouteParameters(
                snapshot.ActiveMode,
                snapshot.SdrWhiteLevelNits,
                snapshot.MinLuminanceNits,
                snapshot.MaxLuminanceNits,
                snapshot.MaxFullFrameLuminanceNits,
                snapshot.RedPrimary,
                snapshot.GreenPrimary,
                snapshot.BluePrimary,
                snapshot.WhitePoint,
                snapshot.DisplayChromaticityReason,
                monitorProfile,
                snapshot.GenerationKey);
            var targetIdentity = string.Join(
                "|",
                route,
                snapshot.DisplayDeviceName,
                snapshot.AdapterLuid.ToString(numberFormat),
                snapshot.SourceId.ToString(numberFormat),
                snapshot.TargetId.ToString(numberFormat),
                snapshot.ColorEncoding.ToString(numberFormat),
                snapshot.BitsPerColorChannel.ToString(numberFormat),
                fp16 ? "Rgba16Float" : "Bgra8Unorm",
                fp16 ? "ScRgbLinear" : "Srgb");
            var parameterGeneration = string.Join(
                "|",
                snapshot.GenerationKey,
                parameters.MonitorProfileGeneration);
            return new PreviewDisplayRouteDecision(
                route,
                snapshot,
                parameters,
                fp16,
                targetIdentity,
                parameterGeneration,
                targetIdentity + "|" + parameterGeneration,
                snapshot.Reason);
        }
    }
}
