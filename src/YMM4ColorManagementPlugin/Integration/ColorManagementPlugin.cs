using System.Globalization;
using YMM4ColorManagementPlugin.Integration.Composition;
using YMM4ColorManagementPlugin.Integration.Localization;
using YMM4ColorManagementPlugin.Integration.Sources.TimelineReads;
using YMM4ColorManagementPlugin.Integration.Sources.FileReads;
using YMM4ColorManagementPlugin.Integration.Ymm4Connections.Features;
using YMM4ColorManagementPlugin.Integration.Ymm4Connections.PublicApi;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.Rendering.DirectX;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Plugin;
using YukkuriMovieMaker.Plugin.FileSource;
using YukkuriMovieMaker.Plugin.Brush;
using YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.Brushes;

namespace YMM4ColorManagementPlugin.Integration
{
    /// <summary>中核を YMM4 へ登録する入口です。互換性を確認できない接続は無効のままにします。
    /// その場合も YMM4 のプラグイン読込みと表示言語の設定は最後まで行えます。</summary>
    public sealed class ColorManagementPlugin : IPlugin, ILocalizePlugin, IColorManagementHost
    {
        private readonly HostLifecycle lifecycle;
        private readonly ColorManagementFeatureResolver features;

        public ColorManagementPlugin()
        {
            lifecycle = new HostLifecycle();
            features = new ColorManagementFeatureResolver(lifecycle);
        }

        public string Name => IntegrationResources.PluginName;
        public bool IsActive => lifecycle.IsActive;
        public string? UnavailableReason => lifecycle.UnavailableReason;

        ColorStatus IColorManagementHost.ConnectionStatus => lifecycle.GetConnectionStatus();

        ColorResult<IColorGraphicsSession> IColorManagementHost.TryBind(IGraphicsDevicesAndContext devices)
            => ColorGraphicsSession.TryBind(this, devices, AttachTimeline, AttachImage, AttachVideo, OpenVideo, SetBrushTarget);

        private ColorResult<IColorFrameReader> AttachImage(ColorGraphicsSession session, IImageFileSource source, SourceReadRequest request)
        {
            HostComposition? host = null;
            var status = lifecycle.GetConnectionStatus(product =>
                product.Host.Api is HostApiFacade api && api.HasFileReads && (host = product.Host) is not null);
            if (status != ColorStatus.Success)
            {
                return ColorResult<IColorFrameReader>.FromStatus(status);
            }
            if (host!.Api is not YMM4ColorManagementPlugin.Rendering.DirectX.Adapters.IColorManagedFileSourceReads files ||
                !files.TryAttachImage(source, session.Devices, out var reader) || reader is null)
            {
                var detail = (host.Api as HostApiFacade)?.NativeFileReads?.GetImageReadFailure(source, session.Devices);
                return ColorResult<IColorFrameReader>.FromStatus(ColorStatus.Unsupported, detail);
            }
            return ColorResult<IColorFrameReader>.Ok(new TypedImageReader(session, source, reader, request,
                new ColorUpdateId((ulong)host.Identities.Get(source).LocalId, 1)));
        }

        private ColorStatus SetBrushTarget(IBrushSource wrapper, SceneDrawingColor target)
        {
            BrushCompositionConnection? brushes = null;
            var status = lifecycle.GetConnectionStatus(product =>
                (brushes = (product.Host.Api as HostApiFacade)?.NativeBrushTargets) is not null);
            return status == ColorStatus.Success ? brushes!.SetBrushTarget(wrapper, target) : status;
        }

        private ColorResult<IVideoFileSource> OpenVideo(ColorGraphicsSession session, string path)
        {
            FileSourceAccess? access = null;
            var status = lifecycle.GetConnectionStatus(product =>
                (access = (product.Host.Api as HostApiFacade)?.NativeFileReads) is not null);
            if (status != ColorStatus.Success)
            {
                return ColorResult<IVideoFileSource>.FromStatus(status);
            }
            return access!.CreateVideo(session.Devices, path) is { } source
                ? ColorResult<IVideoFileSource>.Ok(source)
                : ColorResult<IVideoFileSource>.FromStatus(ColorStatus.Unsupported);
        }

        private ColorResult<IColorFrameReader> AttachVideo(ColorGraphicsSession session, IVideoFileSource source, SourceReadRequest request)
        {
            FileSourceAccess? access = null;
            var status = lifecycle.GetConnectionStatus(product =>
                (access = (product.Host.Api as HostApiFacade)?.NativeFileReads) is not null);
            return status == ColorStatus.Success
                ? access!.AttachVideo(session, source, request)
                : ColorResult<IColorFrameReader>.FromStatus(status);
        }

        private ColorResult<ITimelineColorReader> AttachTimeline(ColorGraphicsSession session, ITimelineSource source)
        {
            UpdatedTimelineSourceAccess? access = null;
            var status = lifecycle.GetConnectionStatus(product =>
                (access = (product.Host.Api as HostApiFacade)?.NativeTimelineReads) is not null);
            return status == ColorStatus.Success
                ? ColorResult<ITimelineColorReader>.Ok(new TypedTimelineReader(session, source, access!))
                : ColorResult<ITimelineColorReader>.FromStatus(status);
        }

        ColorStatus IColorManagementHost.GetFeatureStatus(ColorFeature feature) => feature switch
        {
            ColorFeature.Frames => lifecycle.GetConnectionStatus(current =>
                current.Host.Api is HostApiFacade api && (api.HasFileReads || api.HasTimelineReads)),
            ColorFeature.Transforms => lifecycle.GetConnectionStatus(current => current.Host.Api?.Transform is not null),
            _ => ColorStatus.Unsupported,
        };

        internal Task StartupCleanup => lifecycle.StartupCleanup;
        internal static HostProductComposition? ProductForTests => HostLifecycle.ProductForTests;
        private Task BeginTerminal() => lifecycle.BeginTerminal();

        public void SetCulture(CultureInfo cultureInfo)
        {
            ArgumentNullException.ThrowIfNull(cultureInfo);
            IntegrationResources.Culture = cultureInfo;
        }

        // SDKを参照せず起動する同梱プラグインの内部接続。外部プラグインは型付きホストを使う。

        internal (string Status, int Version, string? Transport, object? Endpoint, string? Reason)
            ResolveBundledColorConnection(string featureId, int version, string transport)
            => features.ResolveFeature(featureId, version, transport);
    }
}
