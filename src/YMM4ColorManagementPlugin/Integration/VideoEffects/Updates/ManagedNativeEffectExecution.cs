using YMM4ColorManagementPlugin.ColorPipeline.Frames.State;
using YMM4ColorManagementPlugin.Integration.VideoEffects.Adapters;
using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.Color;
using System.Diagnostics;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership;
using YMM4ColorManagementPlugin.Rendering.DirectX.Transforms.Effects;
using YukkuriMovieMaker.Player.Video;
using YMM4ColorManagementPlugin.ColorPipeline.Frames;
using YMM4ColorManagementPlugin.ColorPipeline.Projects;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Completion;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Transforms;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.Integration.VideoEffects.Updates
{
    /// <summary>同一フレーム内でネイティブ Update を一回実行します。機能側は所有する候補を渡します。
    /// ホストは実際の描画グラフと描画情報を Pipeline が受理した結果に対応付け、
    /// ネイティブルートの Update 全体が終わるまで、確定したグラフを保持します。</summary>
    internal sealed class ManagedNativeEffectExecution : IDisposable
    {
        private static readonly object failureGate = new(); private static readonly HashSet<object> failed = [];
        private static long nextDrawResult;
        internal DirectXTransformOutputLease Output
        {
            get;
        }
        internal EffectColorState Color
        {
            get;
        }
        internal EffectColorDescription? Actual
        {
            get; private set;
        }
        internal NativeEffectUpdateResult Native
        {
            get;
        }
        internal DirectXCompletionMarker CompletionMarkerForTests => consumer.Marker;
        private readonly IFrameUpdateHold hold;
        private readonly DirectXTransformOutputLease.Consumer consumer;
        private readonly Action check;
        private readonly int thread = Environment.CurrentManagedThreadId;
        private bool closed, completed, completionEnqueued;
        private ManagedNativeEffectExecution(DirectXTransformOutputLease output, EffectColorState color, NativeEffectUpdateResult native,
            IFrameUpdateHold hold, DirectXTransformOutputLease.Consumer consumer, Action check)
        {
            Output = output;
            Color = color;
            Native = native;
            this.hold = hold;
            this.consumer = consumer;
            this.check = check;
        }
        internal static ManagedNativeEffectExecution Execute(FrameStateOwner frames, FrameSourceHandle source, FrameExecutionToken token,
            DirectXFrameIdentityOwner identity, ID2D1DeviceContext context, DirectXTransformOutputLease upstream, ID2D1Image actualInput,
            EffectExecutionStamp effect, EffectColorState color, ColorEncoding processing,
            ManagedEffectProcessingSemantics processingSemantics, ProjectColorDefinitionSnapshot definitions,
            IManagedEffectParticipant participant, EffectDescription description,
            Func<ID2D1Image, EffectDescription, NativeEffectUpdateResult> original, IFrameUseFactory uses, Action check, Action requireRootCurrent, double? projectInputWhiteNits = null, ManagedEffectProjectColorContext? projectOutputContext = null,
            DirectXColorFrameSession? colorFrames = null, bool preserveRepresentations = false, bool canonicalize = true, EffectColorDescription? inputColor = null, EffectFrameRouteSelection? route = null,
            EffectPreviewInputBatch? preview = null)
        {
            var errors = new List<Exception>();
            RetainedSharedFrameInput? retained = null;
            DirectXDerivedFrameInput? derived = null;
            ManagedEffectResult? result = null;
            DirectXTransformOutputLease? output = null;
            IFrameUpdateHold? hold = null;
            DirectXCompletionMarker? marker = null;
            DirectXTransformOutputLease.Consumer? consumer = null;
            ManagedNativeEffectExecution? accepted = null;
            try
            {
                check();
                if (!upstream.CanAliasCompletedGraph(context, upstream.Info, actualInput))
                {
                    marker = DirectXCompletionMarker.Acquire(identity, context, reuseResources: true);
                    Prove(marker, token.Context);
                }
                check();
                retained = frames.RetainSharedInput(source, token, upstream.Use, upstream.Info);
                derived = DirectXDerivedFrameInput.Acquire(identity, context, retained.TakeLease(), upstream.Info, actualInput, uses, marker, check, allowEmptyDrawing: true);
                NativeEffectUpdateResult native = default;
                var drawResult = new HostDrawResultId(effect.HostGeneration, effect.OperationGeneration, Interlocked.Increment(ref nextDrawResult));
                var rawFrames = participant is IColorFrameEffectParticipant;
                var typed = participant is TypedVideoEffectParticipant;
                EffectColorDescription? rawActual = null;
                IManagedEffectParticipant execution = participant;
                if (participant is IColorFrameEffectParticipant rawParticipant)
                {
                    execution = new ColorFrameEffectUpdateAdapter(rawParticipant,
                        colorFrames ?? throw new NotSupportedException("Color frame effect session missing."), raw =>
                        {
                            check();
                            rawActual = raw.Actual;
                            if (raw.Output is not DirectXTransformOutputLease issued || !issued.IsIssuedBy(identity, context)
                                || native.Description is null || !native.Description.TryGetCustomValue<HostDrawResultId>(out var rawDraw, HostDrawResultId.NativeDescriptionKey)
                                || rawDraw != drawResult)
                            {
                                throw new InvalidOperationException("Color frame native result identity differs.");
                            }

                            if (!typed)
                            {
                                using var image = issued.RetainNativeImage(context);
                                if (native.Image is not { NativePointer: not 0 } || image.NativePointer != native.Image.NativePointer)
                                {
                                    throw new InvalidOperationException("Color frame native Output differs from its raw candidate.");
                                }
                            }

                            check();
                        }, preserveRepresentations, canonicalize, inputColor, route, preview, description.Usage);
                }

                result = frames.RunManagedUpdate(source, token, effect, derived.Input, color, processing, definitions, execution, () =>
                {
                    check();
                    native = original(actualInput, description);
                    if (typed && native.Description is { } draw)
                    {
                        native = new(draw.SetCustomValue(drawResult, HostDrawResultId.NativeDescriptionKey), null!);
                    }

                    check();
                }, projectSemantics: processingSemantics, drawResult: drawResult, projectInputWhiteNits: projectInputWhiteNits, projectOutputContext: projectOutputContext);
                check();
                if (result.DrawResult != drawResult || native.Description is null
                    || !native.Description.TryGetCustomValue<HostDrawResultId>(out var actualDrawResult, HostDrawResultId.NativeDescriptionKey)
                    || actualDrawResult != drawResult)
                {
                    throw new InvalidOperationException("Managed native DrawDescription differs from its Host-issued result.");
                }

                if (result.Output is not DirectXTransformOutputLease candidate || !candidate.IsIssuedBy(identity, context) ||
                    (!(rawFrames && preserveRepresentations && !canonicalize) && (!candidate.Info.PixelEncoding.IsCanonical || candidate.Info.Stage != FrameStage.CanonicalWorking)))
                {
                    throw new NotSupportedException("Managed native candidate has no issued Canonical DirectX output.");
                }

                output = (DirectXTransformOutputLease)candidate.Retain();
                check();
                frames.StageManagedRetained(source, token, (ITransformOutputLease)output.Retain(), output.Use);
                check();
                if (!output.Use.TryHoldUpdate(token.Frame, token.Context, out hold))
                {
                    throw new InvalidOperationException("Managed candidate hold unavailable.");
                }

                Return(marker, errors);
                marker = null;
                if (errors.Count != 0)
                {
                    throw new AggregateException(errors);
                }

                marker = DirectXCompletionMarker.Acquire(identity, context, reuseResources: true);
                consumer = output.RegisterConsumer(marker);
                marker = null;
                output.Borrow(context, hold!, consumer, (image, _) =>
                {
                    check();
                    if (native.Description is null || !rawFrames && (native.Image is not { NativePointer: not 0 } || native.Image.NativePointer != image.NativePointer))
                    {
                        throw new InvalidOperationException("Managed native Output differs from its accepted image.");
                    }

                    check();
                    if (rawFrames)
                    {
                        native = new(native.Description, image);
                    }
                });
                var draw = NativeEffectColorMetadata.Attach(native.Description, token, output.Info, result.ColorState, rawFrames && preserveRepresentations && !canonicalize);
                check();
                accepted = new(output, result.ColorState, new(draw, native.Image), hold!, consumer, requireRootCurrent)
                {
                    Actual = output.Info.RgbSemantics is not null ? rawActual : output.Info.PixelEncoding.IsCanonical ? null : rawActual
                };
                output = null;
                hold = null;
                consumer = null;
            }
            catch (Exception error) { errors.Add(error); token.Fault("managed-native-candidate-failed"); }
            if (errors.Count != 0 && consumer is not null)
            {
                try
                {
                    if (consumer.Enqueue(token.Context) != CompositeFrameStatus.Success)
                    {
                        throw new InvalidOperationException("Managed failed input cleanup query rejected.");
                    }

                    Poll(() => consumer.Poll(token.Context));
                }
                catch (Exception cleanup) { errors.Add(cleanup); }
            }

            foreach (var resource in new IDisposable?[] { consumer, hold, output, result, derived, retained, marker })
            {
                Return(resource, errors);
            }

            if (errors.Count != 0)
            {
                token.Fault("managed-native-return-failed");
                Return(accepted, errors);
                if (errors.Count == 1)
                {
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(errors[0]).Throw();
                }

                throw new AggregateException("Managed native candidate and cleanup failed.", errors);
            }
            return accepted!;
        }
        private static void Prove(DirectXCompletionMarker marker, ExecutionContextStamp context)
        {
            if (marker.Enqueue(context) != CompositeFrameStatus.Success)
            {
                throw new InvalidOperationException("Managed input graph query rejected.");
            }

            Poll(() => marker.Poll(context));
        }
        private static void Poll(Func<CompositeFrameStatus> poll)
        {
            var timer = Stopwatch.StartNew();
            CompositeFrameStatus status;
            while ((status = poll()) == CompositeFrameStatus.Busy)
            {
                if (timer.Elapsed > TimeSpan.FromSeconds(10))
                {
                    throw new TimeoutException("Managed native query pending.");
                }

                Thread.Yield();
            }
            if (status != CompositeFrameStatus.Success)
            {
                throw new InvalidOperationException("Managed query failed: " + status);
            }
        }
        internal void EnqueueNativeCompletion(DirectXCompletionMarker.SubmissionBatch? batch = null)
        {
            ObjectDisposedException.ThrowIf(closed, this);
            if (completed || completionEnqueued)
            {
                throw new InvalidOperationException("Managed native completion repeated.");
            }

            check();
            if (consumer.Enqueue(Output.Info.Context, batch) != CompositeFrameStatus.Success)
            {
                throw new InvalidOperationException("Managed candidate query rejected.");
            }

            completionEnqueued = true;
            check();
        }
        internal void CompleteNativeUpdate()
        {
            ObjectDisposedException.ThrowIf(closed, this);
            if (completed)
            {
                throw new InvalidOperationException("Managed native completion repeated.");
            }

            check();
            if (!completionEnqueued)
            {
                EnqueueNativeCompletion();
            }

            Poll(() => consumer.Poll(Output.Info.Context));
            check();
            completed = true;
        }
        internal void CompleteNativeUpdateForCleanup()
        {
            if (completed)
            {
                return;
            }

            ObjectDisposedException.ThrowIf(closed, this);
            if (thread != Environment.CurrentManagedThreadId || hold.Frame != Output.Info.Frame || hold.Context != Output.Info.Context
                || Output.Use is not IFrameUseOwner owner || !owner.IsUpdateHoldOpen(hold) || owner.State is not (FrameUseState.UpdateOpen or FrameUseState.Published))
            {
                throw new InvalidOperationException("Managed cleanup thread/hold changed.");
            }

            if (!completionEnqueued)
            {
                if (consumer.Enqueue(hold.Context) != CompositeFrameStatus.Success)
                {
                    throw new InvalidOperationException("Managed cleanup query rejected.");
                }

                completionEnqueued = true;
            }
            Poll(() => consumer.Poll(hold.Context));
            completed = true;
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
                    failed.Add(resource);
                }
            }
        }
        public void Dispose()
        {
            if (closed)
            {
                return;
            }

            closed = true;
            var errors = new List<Exception>();
            foreach (var resource in new IDisposable[] { consumer, hold, Output })
            {
                Return(resource, errors);
            }

            if (errors.Count != 0)
            {
                lock (failureGate)
                {
                    failed.Add(this);
                }

                throw new AggregateException("Managed native graph return failed.", errors);
            }
        }
    }
}
