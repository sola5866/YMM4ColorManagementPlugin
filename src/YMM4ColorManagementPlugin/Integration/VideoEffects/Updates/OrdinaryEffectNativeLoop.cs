using YMM4ColorManagementPlugin.ColorPipeline.Frames.State;
using YMM4ColorManagementPlugin.Integration.VideoEffects.Adapters;
using YMM4ColorManagementPlugin.PluginApi.Bindings;
using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.Color;
using System.Diagnostics;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership;
using YukkuriMovieMaker.Player.Video;
using YMM4ColorManagementPlugin.ColorPipeline.Effects;
using YMM4ColorManagementPlugin.ColorPipeline.Frames;
using YMM4ColorManagementPlugin.ColorPipeline.Projects;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Completion;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration;
using YMM4ColorManagementPlugin.Rendering.DirectX.Transforms;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.ColorModel.Compilation;

namespace YMM4ColorManagementPlugin.Integration.VideoEffects.Updates
{
    /// <summary>ネイティブループ内で隣り合う通常エフェクトを順番に実行します。
    /// 元の反復順と描画情報は呼び出し側が管理し、各処理器には実際の RGB グラフとその色を渡します。</summary>
    internal sealed class OrdinaryEffectNativeLoop : IDisposable
    {
        private static readonly object failureGate = new();
        private static readonly HashSet<IDisposable> failedReturns = [];
        private readonly FrameStateOwner frames;
        private readonly FrameSourceHandle source;
        private readonly FrameExecutionToken token;
        private readonly DirectXFrameIdentityOwner identity;
        private readonly ID2D1DeviceContext context;
        private readonly DirectXTransformOutputLease upstream;
        private readonly ColorFrameInfo upstreamHeader;
        private readonly IFrameUseFactory uses;
        private readonly int stepCount;
        private readonly Func<int, EffectExecutionStamp> expectedStep;
        private readonly Action requireCurrent;
        private readonly EffectColorDescription inputColor;
        internal EffectColorDescription? Actual => decoded?.Info.RgbSemantics is null ? null : inputColor;
        private readonly int thread = Environment.CurrentManagedThreadId;
        private EffectColorState color;
        private DirectXTransformOutputLease? encoded, decoded;
        private DirectXDerivedFrameInput? initialGraph, finalGraph;
        private IFrameUpdateHold? encodedHold, decodedHold;
        private DirectXTransformOutputLease.Consumer? encodedConsumer, decodedConsumer;
        private ID2D1Image? previous;
        private int next;
        private bool active, closed, nativeCompleted, completionEnqueued;
        internal EffectColorState Color => color;
        internal DirectXCompletionMarker CompletionMarkerForTests => decodedConsumer!.Marker;
        internal ColorFrameInfo FinalHeader
        {
            get
            {
                Check();
                return decoded?.Info ?? throw new InvalidOperationException("Ordinary island has no accepted output.");
            }
        }
        internal OrdinaryEffectNativeLoop(FrameStateOwner frames, FrameSourceHandle source, FrameExecutionToken token,
            DirectXFrameIdentityOwner identity, ID2D1DeviceContext context, DirectXTransformOutputLease borrowedUpstream,
            EffectColorState color, EffectColorDescription inputColor, IFrameUseFactory uses,
            int stepCount, Func<int, EffectExecutionStamp> expectedStep, Action requireCurrent)
        {
            this.frames = frames;
            this.source = source;
            this.token = token;
            this.identity = identity;
            this.context = context;
            upstream = borrowedUpstream;
            upstreamHeader = upstream.Info;
            this.color = color;
            this.inputColor = inputColor;
            this.uses = uses;
            this.stepCount = stepCount;
            this.expectedStep = expectedStep ?? throw new ArgumentNullException(nameof(expectedStep));
            this.requireCurrent = requireCurrent ?? throw new ArgumentNullException(nameof(requireCurrent));
            if (stepCount <= 0 || inputColor.RgbSemantics is null || !inputColor.Encoding.Equals(upstreamHeader.PixelEncoding) || inputColor.Pixels != upstreamHeader.Encoding)
            {
                throw new ArgumentException("Ordinary native effect requires matching input color and adjacent executions.");
            }

            Check();
        }
        internal NativeEffectUpdateResult Update(EffectExecutionStamp exact, ID2D1Image input, EffectDescription description,
            Func<ID2D1Image, EffectDescription, NativeEffectUpdateResult> original, OrdinaryEffectNativeLoop? previousLoop = null)
        {
            try
            {
                Check();
                if (active || next >= stepCount || !exact.IsValid || exact.HostGeneration != source.Root.HostGeneration || expectedStep(next) != exact)
                {
                    throw new InvalidOperationException("Ordinary native island order or invocation changed.");
                }

                Check();
                if (input.NativePointer == 0 || next > 0 && previous?.NativePointer != input.NativePointer)
                {
                    throw new InvalidOperationException("Adjacent native ordinary graph changed.");
                }

                active = true;
                if (next == 0)
                {
                    Initialize(input, previousLoop);
                }

                NativeEffectUpdateResult result = default;
                encoded!.Borrow(context, encodedHold!, encodedConsumer!, (image, _) =>
                {
                    Check();
                    result = original(next == 0 ? image : input, description);
                    Check();
                });
                if (result.Image is null || result.Image.NativePointer == 0 || result.Description is null)
                {
                    throw new InvalidOperationException("Ordinary native result absent.");
                }

                color = OrdinaryEffectColorTransition.Advance(color, exact);
                previous = result.Image;
                next++;
                if (next != stepCount)
                {
                    return result;
                }

                Complete(encodedConsumer!);
                finalGraph = Derive(encoded, result.Image, exact, encodedConsumer!.Marker);
                decoded = finalGraph.RetainOutput();
                frames.StageManagedRetained(source, token, (ITransformOutputLease)decoded.Retain(), decoded.Use);
                OpenConsumer(decoded, out decodedHold, out decodedConsumer);
                ID2D1Image? outputGraph = null;
                decoded.Borrow(context, decodedHold!, decodedConsumer!, (image, _) => outputGraph = image);
                Check();
                return new(NativeEffectColorMetadata.Attach(result.Description, token, decoded.Info, color, true), outputGraph!);
            }
            catch (Exception error)
            {
                token.Fault("ordinary-native-island-failed");
                var errors = new List<Exception> { error };
                active = false; // ここに入った時点で、同期ネイティブ処理の借用はすべて終了している。
                try
                {
                    CompleteNativeUpdateForCleanup();
                }
                catch (Exception cleanup) { errors.Add(cleanup); }
                closed = true;
                Release(errors);
                if (errors.Count == 1)
                {
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
                }

                throw new AggregateException("Ordinary native loop and cleanup failed.", errors);
            }
            finally { active = false; }
        }
        private void Initialize(ID2D1Image nativeInput, OrdinaryEffectNativeLoop? previousLoop)
        {
            var proof = previousLoop?.GetCompletedOutputProof(token, upstream, nativeInput);
            initialGraph = Derive(upstream, nativeInput, completedProducer: proof);
            encoded = initialGraph.RetainOutput();
            frames.StageManagedRetained(source, token, (ITransformOutputLease)encoded.Retain(), encoded.Use);
            OpenConsumer(encoded, out encodedHold, out encodedConsumer);
        }
        // 直前の通常エフェクト列が渡した画像と完了マーカーを、同じ Update の間だけ借りる。
        // 完了マーカーは前の列が所有し、現在の列では入力グラフを借りる間だけ参照する。
        private DirectXCompletionMarker? GetCompletedOutputProof(FrameExecutionToken currentToken, DirectXTransformOutputLease producer, ID2D1Image graph)
        {
            if (closed || active || !ReferenceEquals(token, currentToken) || next != stepCount
                || decoded is null || !decoded.SharesAggregate(producer) || previous?.NativePointer != graph.NativePointer)
            {
                return null;
            }

            Check();
            return encodedConsumer!.Marker;
        }

        internal static long CompletedAliasesForTests, ProducerQueriesForTests;
        internal static bool DisableCompletedAliasesForTests;
        private DirectXDerivedFrameInput Derive(DirectXTransformOutputLease producer, ID2D1Image graph, EffectExecutionStamp? processedRgbEffect = null, DirectXCompletionMarker? completedProducer = null)
        {
            DirectXCompletionMarker? ownedMarker = null;
            var marker = completedProducer;
            RetainedSharedFrameInput? retained = null;
            DirectXDerivedFrameInput? result = null;
            var errors = new List<Exception>();
            try
            {
                // 最後に借用したネイティブ処理が、このキュー上で完了している。
                // Create は借用した完了証明を同期的に検証する。証明の解放は呼び出し側が担当する。
                if (marker is null)
                {
                    if (processedRgbEffect is null && !DisableCompletedAliasesForTests && producer.CanAliasCompletedGraph(context, producer.Info, graph))
                    {
                        Interlocked.Increment(ref CompletedAliasesForTests);
                    }
                    else
                    {
                        ownedMarker = marker = DirectXCompletionMarker.Acquire(identity, context, reuseResources: true);
                        Interlocked.Increment(ref ProducerQueriesForTests);
                        if (marker.Enqueue(token.Context) != CompositeFrameStatus.Success)
                        {
                            throw new InvalidOperationException("Ordinary graph query rejected.");
                        }

                        Poll(() => marker.Poll(token.Context));
                    }
                }
                Check();
                retained = frames.RetainSharedInput(source, token, producer.Use, producer.Info);
                result = DirectXDerivedFrameInput.Acquire(identity, context, retained.TakeLease(), producer.Info, graph, uses, marker, Check, acquireInput: false, allowEmptyDrawing: true, processedRgbEffect: processedRgbEffect);
            }
            catch (Exception error) { errors.Add(error); }
            Return(retained, errors);
            Return(ownedMarker, errors);
            if (errors.Count != 0)
            {
                Return(result, errors);
                throw new AggregateException(errors);
            }
            return result!;
        }
        private void OpenConsumer(DirectXTransformOutputLease output, out IFrameUpdateHold? hold, out DirectXTransformOutputLease.Consumer? consumer)
        {
            consumer = null;
            if (!output.Use.TryHoldUpdate(token.Frame, token.Context, out hold))
            {
                throw new InvalidOperationException("Ordinary graph hold absent.");
            }

            var marker = DirectXCompletionMarker.Acquire(identity, context, reuseResources: true);
            try
            {
                consumer = output.RegisterConsumer(marker);
            }
            catch (Exception error) { try { marker.Dispose(); } catch (Exception cleanup) { throw new AggregateException(error, cleanup); } throw; }
        }
        internal DirectXTransformOutputLease RetainFinalOutput()
        {
            Check();
            if (next != stepCount || decoded is null)
            {
                throw new InvalidOperationException("Ordinary native loop is incomplete.");
            }

            return (DirectXTransformOutputLease)decoded.Retain();
        }
        internal void EnqueueNativeCompletion(DirectXCompletionMarker.SubmissionBatch? batch = null)
        {
            Check();
            if (active || next != stepCount || nativeCompleted || completionEnqueued)
            {
                throw new InvalidOperationException("Ordinary native completion changed.");
            }

            if (decodedConsumer!.Enqueue(token.Context, batch) != CompositeFrameStatus.Success)
            {
                throw new InvalidOperationException("Ordinary native consumer query rejected.");
            }

            completionEnqueued = true;
            Check();
        }
        internal void CompleteNativeUpdate()
        {
            Check();
            if (active || next != stepCount || nativeCompleted)
            {
                throw new InvalidOperationException("Ordinary native completion changed.");
            }

            if (!completionEnqueued)
            {
                EnqueueNativeCompletion();
            }

            Poll(() => decodedConsumer!.Poll(token.Context));
            Check();
            nativeCompleted = true;
        }
        internal void CompleteNativeUpdateForCleanup()
        {
            if (nativeCompleted)
            {
                return;
            }

            ObjectDisposedException.ThrowIf(closed, this);
            if (active || thread != Environment.CurrentManagedThreadId || !identity.IsCurrent(context))
            {
                throw new InvalidOperationException("Ordinary cleanup callback/context changed.");
            }

            var errors = new List<Exception>();
            var unknown = false;
            foreach (var (consumer, output, hold) in new[] { (encodedConsumer, encoded, encodedHold), (decodedConsumer, decoded, decodedHold) })
            {
                if (consumer is null)
                {
                    continue;
                }

                try
                {
                    if (output is null || hold is null || output.Use is not IFrameUseOwner owner
                        || hold.Frame != token.Frame || hold.Context != token.Context || owner.Frame != token.Frame || owner.Context != token.Context)
                    {
                        throw new InvalidOperationException("Ordinary cleanup hold changed.");
                    }

                    if (owner.State == FrameUseState.Abandoned)
                    {
                        unknown = true;
                        continue;
                    }
                    void RequireOpen()
                    {
                        if (!owner.IsUpdateHoldOpen(hold) || owner.State is not (FrameUseState.UpdateOpen or FrameUseState.Published))
                        {
                            throw new InvalidOperationException("Ordinary cleanup hold closed.");
                        }
                    }
                    RequireOpen();
                    if (consumer.Enqueue(token.Context) != CompositeFrameStatus.Success)
                    {
                        throw new InvalidOperationException("Ordinary cleanup query rejected.");
                    }

                    RequireOpen();
                    Poll(() => consumer.Poll(token.Context));
                    RequireOpen();
                }
                catch (Exception error) { errors.Add(error); }
            }
            if (errors.Count != 0)
            {
                throw new AggregateException("Ordinary cleanup query failed.", errors);
            }

            nativeCompleted = !unknown;
        }
        private void Complete(DirectXTransformOutputLease.Consumer consumer)
        {
            Check();
            if (consumer.Enqueue(token.Context) != CompositeFrameStatus.Success)
            {
                throw new InvalidOperationException("Ordinary native consumer query rejected.");
            }

            Poll(() => consumer.Poll(token.Context));
            Check();
        }
        private static void Poll(Func<CompositeFrameStatus> poll)
        {
            var timer = Stopwatch.StartNew();
            CompositeFrameStatus status;
            while ((status = poll()) == CompositeFrameStatus.Busy)
            {
                if (timer.Elapsed > TimeSpan.FromSeconds(10))
                {
                    throw new TimeoutException("Ordinary query pending.");
                }

                Thread.Yield();
            }
            if (status != CompositeFrameStatus.Success)
            {
                throw new InvalidOperationException("Ordinary query failed: " + status);
            }
        }
        private void Check()
        {
            ObjectDisposedException.ThrowIf(closed, this);
            if (thread != Environment.CurrentManagedThreadId || !frames.IsCurrent(source, token) || !identity.IsCurrent(context))
            {
                throw new InvalidOperationException("Ordinary native loop frame/context/thread changed.");
            }

            requireCurrent();
            if (closed || !frames.IsCurrent(source, token) || !identity.IsCurrent(context) || !FrameBorrow.Matches(upstreamHeader, upstream.Info))
            {
                throw new InvalidOperationException("Ordinary native loop closed during observation.");
            }
        }
        private static void Return(IDisposable? resource, List<Exception> errors)
        {
            if (resource is null)
            {
                return;
            }

            try
            {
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
        private void Release(List<Exception> errors)
        {
            foreach (var resource in new IDisposable?[] { decodedConsumer, decodedHold, finalGraph, decoded, encodedConsumer, encodedHold, initialGraph, encoded })
            {
                Return(resource, errors);
            }

            decodedConsumer = null;
            decodedHold = null;
            finalGraph = null;
            decoded = null;
            encodedConsumer = null;
            encodedHold = null;
            initialGraph = null;
            encoded = null;
        }
        public void Dispose()
        {
            if (closed)
            {
                return;
            }

            closed = true;
            var errors = new List<Exception>();
            Release(errors);
            if (errors.Count != 0)
            {
                throw new AggregateException("Ordinary native island closure failed.", errors);
            }
        }
    }
}
