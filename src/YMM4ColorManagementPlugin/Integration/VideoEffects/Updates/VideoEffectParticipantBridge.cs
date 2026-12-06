using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.ColorPipeline.Effects;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Transforms;
using YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration;
using YMM4ColorManagementPlugin.Rendering.DirectX.Transforms.PointChains;

namespace YMM4ColorManagementPlugin.Integration.VideoEffects.Updates
{
    // 内部トランザクションは Pipeline が管理する。公開処理器には当該 Update 中だけ有効な処理スコープを渡す。
    internal sealed class VideoEffectParticipantBridge(IColorManagedVideoEffectProcessor processor)
        : IColorFrameEffectParticipant, IEffectFramePlanningParticipant, IRgbFrameCapability
    {
        internal bool AcceptsIcc => processor is IIccColorFrameParticipant;

        public Task TerminalCompletion => processor.Completion;
        public RgbFrameCapabilities RgbFrameCapabilities { get; } = new(RgbFrameContract.ContractId, [PixelFormat.Rgba32Float], [DrawPrecision.Float32]);
        public EffectFramePlanningDeclaration? DescribeFormats(EffectFramePlanningContext context)
            => (processor as IEffectFramePlanningParticipant)?.DescribeFormats(context);
        internal DirectXPublicRgbPointChainParticipant? PublicPointChain
        {
            get;
        } =
            processor is IDirectXRgbPointMappingEffect mapping ? new(mapping, CaptureProject) : null;
        internal IVideoEffectPreviewInputObserver? PreviewObserver { get; } = (processor as IVideoEffectPreviewInputSource)?.PreviewInputObserver;

        public IColorFrameEffectUpdateScope BeginColorFrameUpdate(IManagedEffectTransaction transaction, IVideoEffectColorFrames frames)
            => BeginColorFrameUpdate(transaction, frames, preview: null);

        internal IColorFrameEffectUpdateScope BeginColorFrameUpdate(IManagedEffectTransaction transaction, IVideoEffectColorFrames frames,
            EffectPreviewInputBatch? preview)
        {
            var project = CaptureProject(transaction.ProjectOutputContext);
            var context = new VideoEffectColorContext(transaction, project);
            IVideoEffectColorUpdate? owned = null;
            try
            {
                owned = processor.BeginUpdate(context, frames) ?? throw new InvalidOperationException("Color-managed effect returned no Update scope.");
                context.RequireCurrent();
                if (preview is not null && PreviewObserver is { } observer)
                {
                    var actual = transaction.Input.Info.Color;
                    preview.Record(observer, new(context.ColorState, project, context.Definitions, actual.Encoding, actual.Pixels, actual.Semantics)
                    {
                        IccProfile = transaction.Input.Info.IccColor?.Profile
                    });
                }
                var result = new Scope(context, owned);
                owned = null;
                return result;
            }
            catch (Exception failure)
            {
                context.Close();
                try
                {
                    owned?.Dispose();
                }
                catch (Exception cleanup) { throw new AggregateException(failure, cleanup); }
                throw;
            }
        }
        internal static ProjectColorContext CaptureProject(ManagedEffectProjectColorContext? value)
        {
            if (value is not null && EffectProcessingProjection.GetFrameColorContext(value) is { } prepared)
            {
                return prepared;
            }

            if (value is not { ProcessingGeneration: > 0, Generation: > 0, WorkingEncoding: not null, WorkingSemantics: not null, WorkingDefinitions: not null }
                || string.IsNullOrWhiteSpace(value.OutputColorSpaceId))
            {
                throw new InvalidOperationException("effect-project-color-context-incomplete");
            }
            // 旧形式のコンテキストも、タイムラインカラースペースと出力色をホストで別々に確定する。
            var working = FreezeColor(value.WorkingDefinitions, value.WorkingEncoding, value.WorkingSemantics);
            var output = FreezeColor(value.WorkingDefinitions, value.Encoding, value.Semantics);
            return new(value.Project, value.ProcessingGeneration, value.Generation, working,
                new(value.OutputColorSpaceId, value.SdrWhiteNits, value.HdrPeakNits), value.InputSdrWhiteNits, output, value.TimelineHdrTargetPeakNits);
        }

        private static RgbColorDescription FreezeColor(IColorDefinitionView definitions, ColorEncoding encoding, ManagedEffectProcessingSemantics semantics)
        {
            var actual = RgbFrameDescriptionResolver.Create(definitions, encoding, semantics.ReferenceKind,
                RgbLuminanceState.Absolute, semantics.ReferenceWhiteNits, semantics.NominalPeakNits, requireInverse: true);
            return RgbFrameDescriptionResolver.Freeze(definitions, encoding, actual.Pixels, actual.Semantics);
        }
        private sealed class Scope(VideoEffectColorContext context, IVideoEffectColorUpdate scope) : IColorFrameEffectUpdateScope
        {
            private bool closed, taken;
            public VideoEffectOutput TakeCandidate()
            {
                ObjectDisposedException.ThrowIf(closed, this);
                context.RequireCurrent();
                if (taken)
                {
                    throw new InvalidOperationException("Effect output already taken.");
                }

                taken = true;
                return scope.TakeOutput() ?? throw new InvalidOperationException("Effect output missing.");
            }
            public void Dispose()
            {
                if (closed)
                {
                    return;
                }

                closed = true;
                context.Close();
                scope.Dispose();
            }
        }
    }
}
