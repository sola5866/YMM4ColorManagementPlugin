using YMM4ColorManagementPlugin.Integration.Composition.Timeline.Graphs;
using YMM4ColorManagementPlugin.ColorPipeline.Frames.State;
using YMM4ColorManagementPlugin.Integration.Sources.TimelineInputs;
using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.Color;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership;
using YMM4ColorManagementPlugin.Rendering.DirectX.Transforms.Encoding;
using YukkuriMovieMaker.Player.Video;
using YMM4ColorManagementPlugin.ColorPipeline.Frames;
using YMM4ColorManagementPlugin.ColorPipeline.Projects;
using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Completion;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration;
using YMM4ColorManagementPlugin.Rendering.DirectX.Transforms;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.Integration.Composition.Timeline.RootUpdates
{
    /// <summary>一回のネイティブルートのコールバックで受理した入力結果を保持します。
    /// 完成した描画グラフが子の参照を独立して確保するまで同期入力を借り続けます。
    /// フレームの登録表、ファクトリーのキャッシュ、ネイティブ処理器の反復処理は呼び出し側が管理します。</summary>
    internal sealed class NativeRootInputBatch(FrameStateOwner frames, FrameSourceHandle source, FrameExecutionToken token,
        DirectXFrameIdentityOwner identity, ID2D1DeviceContext context, Action requireCurrent) : IDisposable
    {
        private readonly int thread = Environment.CurrentManagedThreadId;
        private readonly List<NativeSourceInputExecution.Result> inputs = [];
        // ネイティブ RGB は最後に明示的に適用するアダプターの入力になり、
        // 従来の合成器へ渡す Canonical の子には含めない。
        // その入力の借用と個別のネイティブ完了確認も、同じバッチで管理する。
        private IEnumerable<(IFrameUse Use, ColorFrameInfo Info)> CanonicalInputs => inputs
            .Where(input => input.Output.Info.RgbSemantics is null)
            .Select(input => (input.Output.Use, input.Output.Info));
        private readonly List<object> failedResources = [];
        private static readonly object failureGate = new(); private static readonly HashSet<NativeRootInputBatch> failed = [];
        private bool executing, completed, published, closed;
        internal int Count => inputs.Count;
        internal bool IsExecuting => executing;
        private void Enter(bool publication = false)
        {
            if (closed || thread != Environment.CurrentManagedThreadId || executing || published || (!publication && completed) || publication && !completed)
            {
                throw new InvalidOperationException("Native root input operation is closed, recursive or out of order.");
            }

            executing = true;
        }
        private void Check()
        {
            if (closed || thread != Environment.CurrentManagedThreadId)
            {
                throw new InvalidOperationException("Native root input batch escaped its root callback.");
            }

            requireCurrent();
            if (closed || !frames.IsCurrent(source, token) || !identity.IsCurrent(context))
            {
                throw new InvalidOperationException("Native root input batch changed during observation.");
            }
        }
        /// <summary>現在のコールバック内で使える借用結果を返します。返却はバッチが担当します。
        /// 変換ファクトリーと元のネイティブ入力は、引き続き呼び出し側が所有します。</summary>
        internal NativeSourceInputExecution.Result Execute(ISourceOutput input, BindingStamp binding, EffectExecutionStamp effect, NativeSourceInputPreparation preparation,
            ProjectColorDefinitionSnapshot definitions, DirectXColorEncodingFrameFactory factory, Action<ISourceOutput> original,
            Action<NativeSourceInputExecution.DecodedBorrow, ISourceOutput, Action<ISourceOutput>>? executeDecoded = null, ColorEncodingPlanCache? plans = null, GpuEncodingProgramCache? programs = null)
        {
            Enter();
            NativeSourceInputExecution.Result? result = null;
            try
            {
                Check();
                result = NativeSourceInputExecution.Execute(frames, source, token, identity, context, input, binding, effect, preparation, definitions, factory, original, Check,
                    executeDecoded: executeDecoded, plans: plans, programs: programs);
                // 再入する可能性のあるネイティブ情報を再照会する前に、結果をバッチへ引き取る。
                inputs.Add(result);
                result = null;
                Check();
                return inputs[^1];
            }
            catch (Exception failure)
            {
                token.Fault("native-root-input-batch-failed");
                if (result is not null)
                {
                    try
                    {
                        result.Dispose();
                    }
                    catch (Exception cleanup) { RetainFailed(result); throw new AggregateException(failure, cleanup); }
                }

                throw;
            }
            finally { executing = false; }
        }
        internal void CompleteNativeUpdate()
        {
            Enter();
            try
            {
                Check();
                foreach (var input in inputs)
                {
                    input.CompleteNativeUpdate();
                    Check();
                }
                completed = true;
            }
            catch { token.Fault("native-root-input-completion-failed"); throw; }
            finally { executing = false; }
        }
        internal NativeSourceInputExecution.Result ExecuteCanonical(ISourceOutput input, DirectXTransformOutputLease producer, EffectColorState color,
            Action<ISourceOutput> original, Action<NativeSourceInputExecution.DecodedBorrow, ISourceOutput, Action<ISourceOutput>>? executeDecoded = null, bool useProducerImage = false)
        {
            Enter();
            NativeSourceInputExecution.Result? result = null;
            try
            {
                Check();
                result = NativeSourceInputExecution.ExecuteCanonical(frames, source, token, identity, context, input, producer, color, original, Check, executeDecoded, useProducerImage);
                inputs.Add(result);
                result = null;
                Check();
                return inputs[^1];
            }
            catch (Exception failure)
            {
                token.Fault("native-canonical-input-batch-failed");
                if (result is not null)
                {
                    try
                    {
                        result.Dispose();
                    }
                    catch (Exception cleanup) { RetainFailed(result); throw new AggregateException(failure, cleanup); }
                }

                throw;
            }
            finally { executing = false; }
        }
        // 呼び出し側は完成したネイティブグラフと、実際に使ったキューの完了証明、不変のメタデータを渡す。
        // グラフの各入力は用意済みの参照集合から取得する。
        // バッチが処理を拒否した場合も、渡されたネイティブ記憶領域のハンドルはここで引き取る。
        internal DirectXTransformOutputLease CaptureWorkingGraph(ID2D1Image graph, BindingStamp binding, DirectXCompletionMarker producer, TimelineFrameBounds canvas,
            EffectColorDescription working, IReadOnlyList<(IFrameUse Use, ColorFrameInfo Info)> compositingInputs, IColorDefinitionView definitions, bool intermediate = false,
            IDirectXFrameNativeStorage? ownedStorage = null, IReadOnlyList<(IFrameUse Use, ColorFrameInfo Info)>? graphInputs = null,
            NativeComposedRootFrame.ObservedBounds? observedBounds = null)
            => CaptureWorkingGraphCore(graph, binding, producer, canvas, working, compositingInputs, definitions, intermediate, ownedStorage, graphInputs, observedBounds);
        internal DirectXTransformOutputLease CaptureWorkingGraphForUpdate(ID2D1Image graph, BindingStamp binding, TimelineFrameBounds canvas,
            EffectColorDescription working, IReadOnlyList<(IFrameUse Use, ColorFrameInfo Info)> compositingInputs, IColorDefinitionView definitions, bool intermediate = false,
            IDirectXFrameNativeStorage? ownedStorage = null, IReadOnlyList<(IFrameUse Use, ColorFrameInfo Info)>? graphInputs = null,
            NativeComposedRootFrame.ObservedBounds? observedBounds = null)
            => CaptureWorkingGraphCore(graph, binding, null, canvas, working, compositingInputs, definitions, intermediate, ownedStorage, graphInputs, observedBounds);
        private DirectXTransformOutputLease CaptureWorkingGraphCore(ID2D1Image graph, BindingStamp binding, DirectXCompletionMarker? producer, TimelineFrameBounds canvas,
            EffectColorDescription working, IReadOnlyList<(IFrameUse Use, ColorFrameInfo Info)> compositingInputs, IColorDefinitionView definitions, bool intermediate,
            IDirectXFrameNativeStorage? ownedStorage, IReadOnlyList<(IFrameUse Use, ColorFrameInfo Info)>? graphInputs,
            NativeComposedRootFrame.ObservedBounds? observedBounds)
        {
            var pending = ownedStorage;
            var entered = false;
            try
            {
                Enter(publication: !intermediate);
                entered = true;
                Check();
                var transferred = pending;
                pending = null;
                return producer is null
                    ? NativeComposedRootFrame.AcquireForUpdateGraph(frames, source, token, identity, context, binding, graph, compositingInputs, canvas, working, definitions, Check, transferred, graphInputs, observedBounds)
                    : NativeComposedRootFrame.Acquire(frames, source, token, identity, context, binding, graph, graph, compositingInputs, producer, canvas, working, definitions, transferred, graphInputs, observedBounds: observedBounds);
            }
            catch (Exception failure)
            {
                token.Fault("native-working-subgraph-capture-failed");
                try
                {
                    if (pending is not null)
                    {
                        NativeComposedRootFrame.ReturnUntransferredStorage(pending, producer, identity?.Stamp ?? default);
                    }
                }
                catch (Exception cleanup) { throw new AggregateException(failure, cleanup); }
                throw;
            }
            finally
            {
                if (entered)
                {
                    executing = false;
                }
            }
        }
        internal CompositeFrameInfo PublishAdaptedRoot(DirectXTransformOutputLease ownedCanonical, Func<ColorFrameInfo, CompositeFrameInfo> createInfo)
        {
            Enter(publication: true);
            DirectXTransformOutputLease? remaining = ownedCanonical;
            try
            {
                Check();
                if (remaining.IsUpdateGraph || remaining.Info.Stage != FrameStage.WorkingRgb || remaining.Info.PixelFormat != PixelFormat.Rgba32Float)
                {
                    throw new InvalidOperationException("Working RGB root is required");
                }

                var info = createInfo(remaining.Info);
                frames.StageCompositeRoot(source, token, remaining, info);
                remaining = null;
                frames.PublishTransforms(source, token);
                token.PublishRetirement(true);
                published = true;
                return info;
            }
            catch { token.Fault("native-working-adapter-publication-failed"); throw; }
            finally { remaining?.Dispose(); executing = false; }
        }
        internal void PublishNativePreview(DirectXTransformOutputLease owned, Func<ColorFrameInfo, CompositeFrameInfo> createInfo)
        {
            Enter(publication: true);
            DirectXTransformOutputLease? remaining = owned;
            try
            {
                Check();
                if (remaining.IsUpdateGraph)
                {
                    throw new InvalidOperationException("Callback-local graph cannot be published.");
                }

                var info = createInfo(remaining.Info);
                frames.StageNativePreviewRoot(source, token, remaining, info);
                remaining = null;
                frames.PublishTransforms(source, token);
                token.PublishRetirement(true);
                published = true;
            }
            catch { token.Fault("native-preview-publication-failed"); throw; }
            finally { remaining?.Dispose(); executing = false; }
        }
        internal void PublishRoot(ID2D1Image graph, ID2D1Image layout, BindingStamp binding, DirectXCompletionMarker producer, TimelineFrameBounds canvas,
            Func<ColorFrameInfo, CompositeFrameInfo> createInfo, IReadOnlyList<(IFrameUse Use, ColorFrameInfo Info)>? additionalInputs = null)
        {
            ArgumentNullException.ThrowIfNull(createInfo);
            Enter(publication: true);
            DirectXTransformOutputLease? root = null;
            try
            {
                Check();
                root = NativeComposedRootFrame.Acquire(frames, source, token, identity, context, binding, graph, layout,
                    CanonicalInputs.Concat(additionalInputs ?? []).ToArray(), producer, canvas);
                var info = createInfo(root.Info);
                Check();
                var transferred = root;
                root = null;
                frames.StageCompositeRoot(source, token, transferred, info);
                frames.PublishTransforms(source, token);
                token.PublishRetirement(true);
                published = true;
            }
            catch (Exception failure)
            {
                token.Fault("native-root-batch-publication-failed");
                if (root is not null)
                {
                    try
                    {
                        root.Dispose();
                    }
                    catch (Exception cleanup) { RetainFailed(root); throw new AggregateException(failure, cleanup); }
                }

                throw;
            }
            finally { executing = false; }
        }
        private void RetainFailed(object resource)
        {
            failedResources.Add(resource);
            lock (failureGate)
            {
                failed.Add(this);
            }
        }
        public void Dispose()
        {
            if (closed)
            {
                return;
            }

            if (thread != Environment.CurrentManagedThreadId || executing)
            {
                throw new InvalidOperationException("Native root input cleanup requires its idle acquiring thread.");
            }

            var errors = new List<Exception>();
            if (!completed)
            {
                executing = true;
                try
                {
                    foreach (var input in inputs)
                    {
                        try
                        {
                            input.CompleteNativeUpdateForCleanup();
                        }
                        catch (Exception error) { errors.Add(error); }
                    }
                }
                finally { executing = false; }
            }
            closed = true;
            foreach (var input in inputs)
            {
                try
                {
                    input.Dispose();
                }
                catch (Exception error) { errors.Add(error); }
            }

            if (errors.Count != 0)
            {
                lock (failureGate)
                {
                    failed.Add(this);
                }

                throw new AggregateException("Native root input cleanup failed.", errors);
            }
            inputs.Clear();
        }
    }
}
