using System.Runtime.CompilerServices;
using YMM4ColorManagementPlugin.Preview.DisplayState;
using YMM4ColorManagementPlugin.Preview.DisplayState.MonitorIcc;

namespace YMM4ColorManagementPlugin.Preview.ColorManagement.Adapter
{
    // 本体のモニター観測をカラーマネジメント側の型に読み替える。同じ観測・ICC の内容は描画ごとに読み直さない。
    internal sealed class PreviewDisplayObservations : IWindowsDisplaySnapshotProvider
    {
        private readonly Func<nint, object> latest;
        private readonly Func<nint, bool, object> observe;
        private readonly Action<nint> register;
        private readonly Action<nint> remove;
        private readonly Action invalidate;
        private readonly PreviewDisplayFactsRead describe;
        private readonly ManagedPreviewPlanner? planner;
        internal ManagedPresentationCreate? CreatePresentation
        {
            get;
        }
        internal ManagedPresentationRefreshSelect? SelectRefresh
        {
            get;
        }
        internal ManagedPresentationDecide? DecidePresentation
        {
            get;
        }
        private readonly ConditionalWeakTable<object, WindowsDisplayObservation>.CreateValueCallback convert;
        private readonly ConditionalWeakTable<object, WindowsDisplayObservation> observations = new();
        private readonly ConditionalWeakTable<object, MonitorColorProfileDescriptor> profiles = new();

        internal PreviewDisplayObservations(PreviewDisplayFeature source)
        {
            latest = Endpoint<Func<nint, object>>(source, "latest");
            observe = Endpoint<Func<nint, bool, object>>(source, "observe");
            register = Endpoint<Action<nint>>(source, "register");
            remove = Endpoint<Action<nint>>(source, "remove");
            invalidate = Endpoint<Action>(source, "invalidate");
            describe = Endpoint<PreviewDisplayFactsRead>(source, "describe");
            planner = source("frame-planner") as ManagedPreviewPlanner;
            CreatePresentation = source("create-presentation") as ManagedPresentationCreate;
            SelectRefresh = source("presentation-refresh") as ManagedPresentationRefreshSelect;
            DecidePresentation = source("presentation-target") as ManagedPresentationDecide;
            convert = Read;
        }

        public WindowsDisplayObservation ReadLatest(nint hwnd) => observations.GetValue(latest(hwnd), convert);
        public WindowsDisplayObservation Observe(nint hwnd, bool force = false) => observations.GetValue(observe(hwnd, force), convert);
        public void Register(nint hwnd) => register(hwnd);
        public void Remove(nint hwnd) => remove(hwnd);
        public void Invalidate() => invalidate();

        private WindowsDisplayObservation Read(object key)
        {
            var (display, flags, luminance, chromaticity, profile, revision, numberFormat, route) = describe(key);
            var snapshot = new PreviewDisplaySnapshot(display.Window, display.Device, display.Adapter, display.Source,
                display.Target, (PreviewDisplayModeKind)display.Mode, flags.Supported, flags.Active, flags.Limited,
                flags.HdrSupported, flags.HdrEnabled, flags.WideSupported, flags.WideEnabled,
                (PreviewAdvancedColorMode)display.Advanced, display.Encoding, display.Depth,
                luminance.White, luminance.WhiteReason, luminance.Min, luminance.Peak, luminance.Full, luminance.Reason,
                chromaticity.Red, chromaticity.Green, chromaticity.Blue, chromaticity.White, chromaticity.Reason,
                display.Generation, display.Reason);
            return new(snapshot, profile is { } icc ? profiles.GetValue(icc.Key, _ =>
                MonitorColorProfileDescriptor.FromObservation(icc.Path, icc.Source, icc.Generation, icc.Copy())) : null)
            {
                InvalidationRevision = revision,
                NumberFormat = numberFormat,
                ManagedRoute = route,
                Planner = planner,
                PlanObservation = key,
            };
        }

        private static T Endpoint<T>(PreviewDisplayFeature connection, string operation) where T : class
            => connection(operation) as T ?? throw new NotSupportedException($"Preview observation endpoint {operation} is unavailable.");
    }
}
