using YMM4ColorManagementPlugin.ColorPipeline.Frames.State;
using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.Color;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.ColorPipeline.Frames;
using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.ColorPipeline.Projects;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Direct3D11;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership;
using YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration;
using YMM4ColorManagementPlugin.Rendering.DirectX.Transforms;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.Rendering.DirectX.Transforms.Encoding;

namespace YMM4ColorManagementPlugin.Integration.Sources.TimelineInputs
{
    // 計画の準備と既存の作業 RGB を正確に再利用できる場合を扱う。ネイティブ処理の呼び出しはもう一方の部分型で行う。
    internal static partial class NativeSourceInputExecution
    {
        internal static bool TryRetainWorkingInput(FrameStateOwner frames, FrameSourceHandle source, FrameExecutionToken token,
            DirectXTransformOutputLease producer, ID2D1DeviceContext context, EffectColorDescription working,
            ProjectColorDefinitionSnapshot definitions, ColorEncodingPlanCache plans, out DirectXTransformOutputLease? result)
        {
            result = null;
            var h = producer.Info;
            if (h.Stage != FrameStage.WorkingRgb || h.Frame != token.Frame || h.Context != token.Context
                || h.PixelFormat != PixelFormat.Rgba32Float || h.Precision != DrawPrecision.Float32 || h.Encoding.Alpha != AlphaMode.Premultiplied
                || !h.PixelEncoding.Equals(working.Encoding) || h.Encoding != working.Pixels || h.RgbSemantics != working.RgbSemantics || h.ColorOrNull is not { } actual)
            {
                return false;
            }

            var geometry = new FrameRasterGeometry(h.SemanticBounds, h.DrawingBounds, h.LayoutBounds);
            if (h.DrawingBounds != geometry.RasterBounds || h.RasterBounds != geometry.RasterBounds
                || h.Storage != new StorageDimensions(geometry.StorageWidth, geometry.StorageHeight))
            {
                return false;
            }

            ResolvedRgbEncodingPlan prepared;
            lock (plans)
            {
                prepared = plans.Prepare(definitions.View, working.Encoding.Definition!, working.Encoding.Parameters,
                working.Pixels.ReferenceWhite, working.Pixels.NominalPeak, requireInverse: true);
            }

            if (!RgbFrameDescriptionResolver.HasSameFrozenColor(actual, prepared.FreezeActual(working.RgbSemantics!.ReferenceKind)))
            {
                return false;
            }

            using var image = producer.RetainNativeImage(context);
            if (!producer.CanAliasCompletedGraph(context, h, image)
                || producer.GetValidatedSurface(context, h, image) is null && producer.GetValidatedGraph(context, h, image) is null)
            {
                return false;
            }

            using var retained = frames.RetainSharedInput(source, token, producer.Use, h);
            result = (DirectXTransformOutputLease)retained.TakeLease();
            return true;
        }
        internal static DirectXTransformOutputLease AdaptRgb(FrameStateOwner frames, FrameSourceHandle source, FrameExecutionToken token,
            DirectXTransformOutputLease producer, ID2D1DeviceContext context, EffectExecutionStamp effect, EffectColorState color,
            ProjectColorDefinitionSnapshot definitions, DirectXColorEncodingFrameFactory factory,
            EffectColorDescription? working = null, ColorEncodingPlanCache? plans = null, GpuEncodingProgramCache? programs = null)
        {
            using var input = producer.AcquireInput(context);
            var participant = new Participant();
            using var result = frames.RunManagedUpdate(source, token, effect, input, color, null, definitions, participant, () =>
            {
                var transaction = participant.Transaction;
                var h = transaction.Input.Info;
                PreparedRgbExecution Prepare()
                {
                    if (working is not null)
                    {
                        var geometry = new FrameRasterGeometry(h.SemanticBounds, h.DrawingBounds, h.LayoutBounds);
                        var request = new RgbFrameRequest(h.Frame, "native-working-boundary", effect.ContextGeneration, effect.OperationGeneration, FrameStage.WorkingRgb,
                            working.Encoding, working.Pixels, working.RgbSemantics ?? throw new InvalidOperationException("Working meaning absent"), PixelFormat.Rgba32Float, DrawPrecision.Float32,
                            new(geometry.StorageWidth, geometry.StorageHeight), h.SemanticBounds, geometry.RasterBounds, h.LayoutBounds, geometry.RasterBounds);
                        return h.RgbSemantics is null ? PreparedRgbExecution.FromLegacy(h, request, definitions.View, NumericPixelPolicy.StandardCompatible, plans, programs: programs) :
                            PreparedRgbExecution.Create(h, request, definitions.View, null, NumericPixelPolicy.StandardCompatible, cache: plans, programs: programs);
                    }
                    return PreparedRgbExecution.FromLegacy(h, definitions.View, NumericPixelPolicy.StandardCompatible, plans, programs: programs);
                }
                PreparedRgbExecution prepared;
                if (plans is null)
                {
                    prepared = Prepare();
                }
                else
                {
                    lock (plans)
                    {
                        prepared = Prepare();
                    }
                }

                var output = factory.ExecuteRgb(transaction, prepared);
                participant.Scope.Complete(new(output, color, new(effect.HostGeneration, effect.OperationGeneration, 1)));
            });
            return (DirectXTransformOutputLease)result.Output.Retain();
        }
        // 準備段階では計画を作るだけで、GPU 処理やネイティブ Update は開始しない。
        // 小数座標や切り抜きがあるグラフ、未対応のプログラムは共通の経路へ渡す。
        internal static PreparedRgbExecution? PrepareStockWorkingRgb(ColorFrameInfo h, EffectExecutionStamp effect,
            EffectColorDescription working, ProjectColorDefinitionSnapshot definitions, ColorEncodingPlanCache? plans, GpuEncodingProgramCache? programs = null)
        {
            var geometry = new FrameRasterGeometry(h.SemanticBounds, h.DrawingBounds, h.LayoutBounds);
            if (h.RgbSemantics is null || h.PixelFormat != PixelFormat.Rgba32Float || h.Precision != DrawPrecision.Float32
                || h.PixelEncoding.Equals(working.Encoding) || h.SemanticBounds != geometry.RasterBounds || h.DrawingBounds != geometry.RasterBounds
                || h.LayoutBounds != geometry.RasterBounds || h.RasterBounds != geometry.RasterBounds
                || h.Storage != new StorageDimensions(geometry.StorageWidth, geometry.StorageHeight))
            {
                return null;
            }

            var request = new RgbFrameRequest(h.Frame, "native-stock-working-input", effect.ContextGeneration, effect.OperationGeneration, FrameStage.WorkingRgb,
                working.Encoding, working.Pixels, working.RgbSemantics ?? throw new InvalidOperationException("Working meaning absent"), PixelFormat.Rgba32Float, DrawPrecision.Float32,
                new(geometry.StorageWidth, geometry.StorageHeight), h.SemanticBounds, geometry.RasterBounds, h.LayoutBounds, geometry.RasterBounds);
            PreparedRgbExecution Prepare() => PreparedRgbExecution.Create(h, request, definitions.View, null, NumericPixelPolicy.StandardCompatible, plans, programs: programs);
            PreparedRgbExecution prepared;
            if (plans is null)
            {
                prepared = Prepare();
            }
            else
            {
                lock (plans)
                {
                    prepared = Prepare();
                }
            }

            if (prepared.Program is null)
            {
                return null;
            }

            return prepared;
        }
    }
}
