using YMM4ColorManagementPlugin.ColorPipeline.Frames.State;
using YMM4ColorManagementPlugin.PluginApi.Bindings;
using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership;
using YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.ColorPipeline.Frames;
using YMM4ColorManagementPlugin.ColorPipeline.Projects;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Completion;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Transforms;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.Rendering.DirectX.Transforms.Encoding;

namespace YMM4ColorManagementPlugin.Integration.Composition.Timeline.Graphs
{
    /// <summary>外側のフレーム内で不変の作業 RGB を一回複製します。
    /// スロット、クエリー、記憶領域は Rendering、準備済み出力への参照は Pipeline が所有します。</summary>
    internal static class NativeWorkingRgbSubgraphCopy
    {
        private static readonly object failureGate = new();
        private static readonly HashSet<IDisposable> failedReturns = [];
        internal static Action<IDisposable>? BeforeReturnForTests;
        internal static Action? BeforeStageForTests;
        internal static int FailedReturnCountForTests
        {
            get
            {
                lock (failureGate)
                {
                    return failedReturns.Count;
                }
            }
        }
        private static void ReturnOwned(IDisposable? resource, List<Exception> errors)
        {
            if (resource is null)
            {
                return;
            }

            try
            {
                BeforeReturnForTests?.Invoke(resource);
                resource.Dispose();
            }
            catch (Exception error)
            {
                errors.Add(error);
                lock (failureGate)
                {
                    failedReturns.Add(resource);
                }
            }
        }
        // 取得した参照をここで保持している間だけ、完成したネイティブグラフを借りる。
        // 後片付けで例外が起きても、受理済みの複製を未処理のまま失わないようにする。
        internal static DirectXTransformOutputLease ExecuteCaptured(FrameExecutionToken token,
            Func<DirectXTransformOutputLease> capture, Func<DirectXTransformOutputLease, DirectXTransformOutputLease> execute)
        {
            DirectXTransformOutputLease? captured = null, copy = null;
            var errors = new List<Exception>();
            try
            {
                captured = capture();
                copy = execute(captured);
            }
            catch (Exception error) { errors.Add(error); }
            finally { ReturnOwned(captured, errors); }
            if (errors.Count == 0)
            {
                return copy ?? throw new InvalidOperationException("Nested copy absent.");
            }

            token.Fault("native-working-rgb-subgraph-capture-return-failed");
            ReturnOwned(copy, errors);
            Throw(errors);
            return null!;
        }
        private static void Throw(List<Exception> errors)
        {
            if (errors.Count == 1)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(errors[0]).Throw();
            }

            throw new AggregateException("Native Working RGB subgraph execution and cleanup failed.", errors);
        }
        internal static DirectXTransformOutputLease Execute(FrameStateOwner frames, FrameSourceHandle source, FrameExecutionToken token,
            DirectXFrameIdentityOwner identity, ID2D1DeviceContext context, DirectXTransformOutputLease borrowedGraph, ID2D1Image nativeGraph,
            DirectXCompletionMarker? producer, DirectXColorEncodingFrameFactory slot, ProjectColorDefinitionSnapshot definitions,
            EffectExecutionStamp effect, Action requireCurrent, EffectColorDescription? readTarget = null,
            ColorEncodingPlanCache? plans = null, GpuEncodingProgramCache? programs = null, bool queueRoot = false)
        {
            requireCurrent();
            var header = borrowedGraph.Info;
            if (header.Frame != token.Frame || header.Context != token.Context || header.Stage != FrameStage.WorkingRgb
                || header.RgbSemantics is null || header.PixelFormat != PixelFormat.Rgba32Float)
            {
                throw new InvalidOperationException("Nested copy requires its exact outer Working RGB graph.");
            }

            DirectXDerivedFrameInput? input = null;
            DirectXTransformOutputLease? copy = null;
            var errors = new List<Exception>();
            try
            {
                var canvas = header.Provenance == "host-completed-working-empty-root" ? header.SemanticBounds : (FrameBounds?)null;
                input = producer is null
                    ? DirectXDerivedFrameInput.AcquireForUpdateGraph(identity, context, borrowedGraph.Retain(), header, nativeGraph,
                        YMM4ColorManagementPlugin.ColorPipeline.Composition.PipelineComposition.CreateFrameUseFactory(), frames.AcquireUpdateReadAuthority(source, token), requireCurrent, emptyCanonicalCanvas: canvas)
                    : DirectXDerivedFrameInput.Acquire(identity, context, borrowedGraph.Retain(), header, nativeGraph,
                        YMM4ColorManagementPlugin.ColorPipeline.Composition.PipelineComposition.CreateFrameUseFactory(), producer, requireCurrent, emptyCanonicalCanvas: canvas);
                copy = (DirectXTransformOutputLease)frames.RunInternalCapture(source, token, effect, input.Input, (authority, ownedInput) =>
                {
                    requireCurrent();
                    var inputInfo = ownedInput.Info;
                    if (readTarget is not null && (!inputInfo.PixelEncoding.Equals(readTarget.Encoding)
                        || inputInfo.Encoding != readTarget.Pixels || inputInfo.RgbSemantics != readTarget.RgbSemantics))
                    {
                        return slot.ExecuteConvertedCapture(authority, ownedInput, effect, PrepareConversion(inputInfo, readTarget));
                    }

                    var prepared = PreparedRgbExecution.MaterializedCopy(inputInfo, definitions.View, NumericPixelPolicy.StandardCompatible);
                    return slot.ExecuteCapture(authority, ownedInput, effect, null, prepared, queueRoot: queueRoot);
                });
                requireCurrent();
                BeforeStageForTests?.Invoke();
                frames.StageManagedRetained(source, token, (ITransformOutputLease)copy.Retain(), copy.Use);
                requireCurrent();
            }
            catch (Exception error) { errors.Add(error); }
            finally { ReturnOwned(input, errors); }
            if (errors.Count == 0)
            {
                return copy ?? throw new InvalidOperationException("Nested copy result absent.");
            }

            token.Fault("native-working-rgb-subgraph-copy-return-failed");
            ReturnOwned(copy, errors);
            Throw(errors);
            return null!;

            PreparedRgbExecution PrepareConversion(ColorFrameInfo inputInfo, EffectColorDescription target)
            {
                PreparedRgbExecution Prepare() => PreparedRgbExecution.ForEffect(inputInfo, target, definitions.View,
                    effect.ContextGeneration, effect.OperationGeneration, NumericPixelPolicy.StandardCompatible, plans, programs: programs);
                if (plans is null)
                {
                    return Prepare();
                }

                lock (plans)
                {
                    return Prepare();
                }
            }
        }
    }
}
