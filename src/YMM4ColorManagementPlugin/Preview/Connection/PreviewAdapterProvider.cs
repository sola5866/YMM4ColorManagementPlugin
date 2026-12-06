using YMM4ColorManagementPlugin.Packaging;
using YukkuriMovieMaker.Plugin;
using YukkuriMovieMaker.Player.Video;

namespace YMM4ColorManagementPlugin.Preview.Connection
{
    internal static class PreviewAdapterProvider
    {
        private static readonly EmbeddedAdapterLoader Loader =
            new(typeof(PreviewAdapterProvider).Assembly, "YMM4ColorManagementPlugin.Preview.EmbeddedAdapter.dll");

        public static IPlugin? Create(Type target, Type contract)
            => target == typeof(ColorManagementPreviewPlugin)
                && contract.FullName == "YMM4ColorManagementPlugin.Rendering.DirectX.Adapters.IColorManagedPreviewPlugin"
                ? CreateAdapter()
                : null;

        internal static DirectPreviewCallbacks? OpenDirect(object endpoint, Action refresh, Func<ITimelineSource, bool> trackSource)
        {
            var adapter = CreateAdapter();
            var open = adapter.GetType().GetMethod("OpenDirect", [typeof(object), typeof(Action), typeof(Func<ITimelineSource, bool>)]);
            return open?.Invoke(adapter, [endpoint, refresh, trackSource]) is DirectPreviewCallbacks callbacks ? callbacks : null;
        }

        private static IPlugin CreateAdapter() => Loader.Create("YMM4ColorManagementPlugin.Preview.ColorManagement.Adapter.PreviewDisplayAdapter",
            (PreviewDisplaySettingsRead)PreviewDisplayConnection.CaptureSettings,
            (PreviewDisplayToneWrite)PreviewDisplayConnection.WriteTone,
            (PreviewDisplaySettingsSubscribe)PreviewDisplayConnection.SubscribeSettings,
            (Func<PreviewDisplayFeature>)PreviewDisplayConnection.GetDisplayObservations);
    }
}