using YMM4ColorManagementPlugin.ColorPipeline.Frames.State;
using YMM4ColorManagementPlugin.ColorPipeline.Frames.Use;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.FileSource;
using YMM4ColorManagementPlugin.PluginApi.FileWriter;
using YMM4ColorManagementPlugin.PluginApi.Registration;
using YMM4ColorManagementPlugin.ColorPipeline.Frames;
using YMM4ColorManagementPlugin.ColorPipeline.Effects;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.ColorPipeline.Composition
{
    /// <summary>中核が共通のファクトリーを描画層に渡し、各機能は利用側のインターフェースを受け取ります。</summary>
    internal static class PipelineComposition
    {
        internal static YMM4ColorManagementPlugin.ColorPipeline.Preview.CompositeFrameProvider CreateCompositeFrameProvider(FrameStateOwner frames, ICompositeFramePresenter presenter,
            CompositeFrameCaptureFactory capture, Func<long>? clock = null, Func<Action, int, IDisposable>? schedule = null, ICpuResourceMemoryBudget? cpuMemory = null) => new(frames, presenter, capture, clock, schedule, cpuMemory);
        internal static YMM4ColorManagementPlugin.ColorPipeline.Preview.CompositeFramePresenter CreateCompositeFramePresenter(FrameStateOwner frames) => new(frames, frames.ObserveComposite);
        internal static YMM4ColorManagementPlugin.ColorPipeline.Input.Assignment.SourceAssignmentOwner CreateSourceAssignmentOwner(long generation) => new(generation);
        internal static YMM4ColorManagementPlugin.ColorPipeline.Transforms.Execution.PreparedTransformSessionTerminalOwner CreateTransformSessionTerminalOwner() => new();
        internal static YMM4ColorManagementPlugin.ColorPipeline.Export.Execution.ExportOperationCoordinator CreateExportOperationCoordinator(YMM4ColorManagementPlugin.ColorPipeline.Projects.ProjectColorPolicyRenderScope scopes) => new(scopes);
        internal static YMM4ColorManagementPlugin.ColorPipeline.Preview.CompositeFramePresenter CreateCompositeFramePresenter(FrameStateOwner frames, Func<HostObjectId, YMM4ColorManagementPlugin.ColorPipeline.Preview.CompositeFrameObservation?> observe) => new(frames, observe);
        internal static YMM4ColorManagementPlugin.ColorPipeline.Input.Sessions.Video.VideoInputSession CreateVideoInputSession(HostObjectId source, string session, BindingStamp binding, VideoInputSourceSignal attached, Func<VideoInputResolutionSnapshot> resolution, Func<bool> bindingCurrent, Action disconnect) => new(source, session, binding, attached, resolution, bindingCurrent, disconnect);
        internal static YMM4ColorManagementPlugin.ColorPipeline.Input.Sessions.Video.VideoInputSession CreateNativeVideoInputSession(HostObjectId source, string session, BindingStamp binding, VideoInputSourceSignal attached, Func<VideoInputResolutionSnapshot> resolution, Func<bool> bindingCurrent, Action disconnect) => new(source, session, binding, attached, resolution, bindingCurrent, disconnect);
        internal static YMM4ColorManagementPlugin.ColorPipeline.Input.Sessions.Video.VideoInputSessionOwner CreateVideoInputSessionOwner() => new();
        internal static YMM4ColorManagementPlugin.ColorPipeline.Preview.PreviewOwnerCoordinator CreatePreviewOwnerCoordinator(ParticipantRegistry registry, IColorManagementHost host, long generation, ICompositeFramePresenter presenter, ICompositeFrameRootRegistrar registrar, ICompositionRefreshSource refresh, YMM4ColorManagementPlugin.ColorPipeline.Preview.PreviewSettingsBinding settings, Func<bool>? beforeFirstPlayer = null) => new(registry, host, generation, presenter, registrar, refresh, settings, beforeFirstPlayer);
        internal static YMM4ColorManagementPlugin.ColorPipeline.Input.Sessions.Image.ImageInputAdmission CreateImageInputAdmission(Func<bool> participationEnabled) => new(participationEnabled);
        internal static ITransformHost CreateTransformHost(ParticipantRegistry registry) => new YMM4ColorManagementPlugin.ColorPipeline.Transforms.TransformPreparationHost(registry);
        internal static EffectProcessorSessionOwner CreateEffectProcessorSessionOwner(long hostGeneration) => new(hostGeneration);
        internal static IFrameUseFactory CreateFrameUseFactory() => new FrameUseFactory();
        internal static FrameStateOwner CreateFrameStateOwner(IFrameUpdateRetirementFactory retirementFactory, IFrameDrawRetirementFactory? drawFactory = null)
        {
            ArgumentNullException.ThrowIfNull(retirementFactory);
            return new(retirementFactory, drawFactory);
        }
    }
}
