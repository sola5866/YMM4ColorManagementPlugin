using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.Integration.Sources.TimelineReads;
using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.FileSource;
using YMM4ColorManagementPlugin.PluginApi.Preview;
using YMM4ColorManagementPlugin.PluginApi.FileWriter;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.Rendering.DirectX.Adapters;
using YukkuriMovieMaker.Plugin.Brush;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Plugin;
using YukkuriMovieMaker.Plugin.FileSource;

namespace YMM4ColorManagementPlugin.Integration.Ymm4Connections.PublicApi
{
    internal sealed record HostEndpoints(ICompositeFrameProvider Frames, IItemSourceColorStatusHost SourceStatus, IItemSourceColorRefreshHost SourceRefresh,
        bool ManagedWriter = false, bool ManagedVideoInput = false, bool OriginalImageInput = false,
        IColorManagedBrushTargets? BrushTargets = null, IColorManagedSourceReads? SourceReads = null,
        IColorManagedFileSourceAccess? FileReads = null, UpdatedTimelineSourceAccess? UpdatedTimelineReads = null);

    /// <summary>ネイティブ側の接続先は中核の組み立て時に受け取ります。
    /// 登録、ソース、フレーム、設定、操作の表は、それぞれの既存所有者が管理します。</summary>
    internal sealed class HostApiFacade(HostEndpoints endpoints, ITransformHost? transform, IManagedEffectHost effects,
        ICpuResourceMemoryBudget? cpuMemory = null, Func<long, IGpuResourceMemoryBudget?>? adapterMemory = null,
        Func<IResourceMemoryObservation, IGpuResourceMemoryBudget?>? admitAdapter = null) : IColorManagementHost, IResourceMemoryHost, IColorManagedBrushTargets, IColorManagedSourceReads, IColorManagedUpdatedTimelineReads, IColorManagedTimelineDrawReads, IColorManagedFileSourceAccess
    {
        internal InternalHooks.Brushes.BrushCompositionConnection? NativeBrushTargets =>
            endpoints.BrushTargets as InternalHooks.Brushes.BrushCompositionConnection;
        internal bool HasTimelineReads => endpoints.UpdatedTimelineReads is not null;
        internal UpdatedTimelineSourceAccess? NativeTimelineReads => endpoints.UpdatedTimelineReads;
        internal Sources.FileReads.FileSourceAccess? NativeFileReads => endpoints.FileReads as Sources.FileReads.FileSourceAccess;
        public CompositeFrameStatus TryAcquireUpdated(ITimelineSource source, ID2D1DeviceContext context,
            out IUpdatedTimelineRgbRead? read, TimelineRgbSpace space, FrameStamp? expected)
        {
            read = null;
            return endpoints.UpdatedTimelineReads?.TryAcquireUpdated(source, context, out read, space, expected)
                ?? CompositeFrameStatus.ProviderStopped;
        }

        long IColorManagedTimelineDrawReads.HostGeneration => endpoints.UpdatedTimelineReads?.HostGeneration ?? 0;

        public CompositeFrameStatus TryGetUpdatedDrawFrame(ITimelineSource source, ID2D1DeviceContext context,
            out UpdatedTimelineDrawFrame? frame)
        {
            frame = null;
            return endpoints.UpdatedTimelineReads?.TryGetUpdatedDrawFrame(source, context, out frame)
                ?? CompositeFrameStatus.ProviderStopped;
        }

        internal bool HasFileReads => endpoints.FileReads is not null;
        IVideoFileSource? IColorManagedFileSourceAccess.CreateVideo(IGraphicsDevices devices, string path)
            => (endpoints.FileReads ?? throw new InvalidOperationException("File RGB reads are unavailable.")).CreateVideo(devices, path);
        ICpuResourceMemoryBudget? IResourceMemoryHost.CpuMemory => cpuMemory;
        IGpuResourceMemoryBudget? IResourceMemoryHost.GetAdapterMemory(long luid) => adapterMemory?.Invoke(luid);
        IGpuResourceMemoryBudget? IResourceMemoryHost.AdmitAdapterMemory(IResourceMemoryObservation observation)
        {
            if (admitAdapter is not null)
            {
                return admitAdapter(observation);
            }

            observation.Dispose();
            return null;
        }
        public HostDescriptor Descriptor
        {
            get;
        } = new("ymm4-color-management-host", PluginApiContract.CanonicalContractId,
            new[] { PluginRole.Effect }.Concat(transform is null ? [] : new[] { PluginRole.Transform }).Concat(endpoints.ManagedWriter ? new[] { PluginRole.Writer } : [])
                .Concat(endpoints.ManagedVideoInput ? new[] { PluginRole.VideoInput } : []).Concat(endpoints.OriginalImageInput ? new[] { PluginRole.ImageSource } : []));
        public IPreviewHost? Preview => null;
        public ITransformHost? Transform => transform;
        IManagedEffectHost IColorManagementHost.Effects => effects;
        public ICompositeFrameProvider Frames => endpoints.Frames;
        public IItemSourceColorStatusHost SourceStatus => endpoints.SourceStatus;
        public IItemSourceColorRefreshHost SourceRefresh => endpoints.SourceRefresh;
        bool IColorManagedBrushTargets.SetBrushTarget(IBrushSource wrapper, ResolvedRgbColor targetColor, double sdrPlacementWhiteNits)
            => endpoints.BrushTargets?.SetBrushTarget(wrapper, targetColor, sdrPlacementWhiteNits) ?? false;
        bool IColorManagedSourceReads.TryAttach(ITimelineSource source, out IColorManagedSourceReader? reader)
        {
            reader = null;
            return endpoints.SourceReads?.TryAttach(source, out reader) ?? false;
        }
        bool IColorManagedFileSourceReads.TryAttachImage(IImageFileSource source, IGraphicsDevicesAndContext devices,
            out IColorManagedImageFileReader? reader)
        {
            reader = null;
            return endpoints.FileReads?.TryAttachImage(source, devices, out reader) ?? false;
        }
        bool IColorManagedFileSourceReads.TryAttachVideo(IVideoFileSource source, out IColorManagedVideoFileReader? reader)
        {
            reader = null;
            return endpoints.FileReads?.TryAttachVideo(source, out reader) ?? false;
        }
    }
}
