using System.Globalization;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.Integration.Composition;
using YMM4ColorManagementPlugin.Integration.Localization;
using YMM4ColorManagementPlugin.Integration.Sources.TimelineReads;
using YMM4ColorManagementPlugin.Integration.Sources.FileReads;
using YMM4ColorManagementPlugin.Integration.Ymm4Connections.PublicApi;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Plugin;
using YukkuriMovieMaker.Plugin.FileSource;

namespace YMM4ColorManagementPlugin.Integration
{
    /// <summary>中核を YMM4 へ登録する入口です。互換性を確認できない接続は無効のままにします。
    /// その場合も YMM4 のプラグイン読込みと表示言語の設定は最後まで行えます。</summary>
    public sealed partial class ColorManagementPlugin : IPlugin, ILocalizePlugin, IColorManagementHost, IColorTimelineUpdates
    {
        private readonly HostLifecycle lifecycle = new();

        public string Name => IntegrationResources.PluginName;
        public bool IsActive => lifecycle.IsActive;
        public string? UnavailableReason => lifecycle.UnavailableReason;

        ColorStatus IColorManagementHost.ConnectionStatus => lifecycle.GetConnectionStatus();

        ColorResult<IColorGraphicsSession> IColorManagementHost.TryBind(IGraphicsDevicesAndContext devices)
            => ColorGraphicsSession.TryBind(this, devices, AttachTimelineOutput, AttachImageOutput, AttachVideoOutput);

        IDisposable IColorTimelineUpdates.RegisterPreDrawReader(Func<ITimelineSource, IGraphicsDevicesAndContext, bool> prepare,
            Action<ITimelineSource> sourceClosing, Action<object> playerClosing, bool prepareLinearDecode)
            => lifecycle.RequireActiveFeatureHost().Host.PreDrawReaders.Register(prepare, sourceClosing, playerClosing, prepareLinearDecode);

        bool IColorTimelineUpdates.IsCurrentSrgb(ITimelineSource source, ID2D1DeviceContext context)
        {
            UpdatedTimelineSourceAccess? access = null;
            return lifecycle.GetConnectionStatus(product => (access = product.Generated?.UpdatedTimelineReads) is not null)
                == ColorStatus.Success && access!.IsCurrentSrgb(source, context);
        }

        private ColorResult<IColorSourceOutput> AttachImageOutput(ColorGraphicsSession session, IImageFileSource source, SourceReadRequest request)
        {
            FileSourceAccess? access = null;
            var status = lifecycle.GetConnectionStatus(product =>
                (access = (product.Host.Api as HostApiFacade)?.NativeFileReads) is not null);
            return status == ColorStatus.Success
                ? access!.AttachImageOutput(session, source, request)
                : ColorResult<IColorSourceOutput>.FromStatus(status);
        }

        private ColorResult<IColorSourceOutput> AttachVideoOutput(ColorGraphicsSession session, IVideoFileSource source, SourceReadRequest request)
        {
            FileSourceAccess? access = null;
            var status = lifecycle.GetConnectionStatus(product =>
                (access = (product.Host.Api as HostApiFacade)?.NativeFileReads) is not null);
            return status == ColorStatus.Success
                ? access!.AttachVideoOutput(session, source, request)
                : ColorResult<IColorSourceOutput>.FromStatus(status);
        }

        private ColorResult<IColorSourceOutput> AttachTimelineOutput(ColorGraphicsSession session, ITimelineSource source, TimelineRgbSpace space)
        {
            UpdatedTimelineSourceAccess? access = null;
            var status = lifecycle.GetConnectionStatus(product =>
                (access = (product.Host.Api as HostApiFacade)?.NativeTimelineReads) is not null);
            return status == ColorStatus.Success
                ? ColorResult<IColorSourceOutput>.Ok(new TimelineSourceOutput(session, source, access!, space))
                : ColorResult<IColorSourceOutput>.FromStatus(status);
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
    }
}
