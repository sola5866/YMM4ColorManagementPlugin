using YMM4ColorManagementPlugin.ColorPipeline.Frames.State;
using YMM4ColorManagementPlugin.PluginApi.Bindings;
using YMM4ColorManagementPlugin.PluginApi.Bindings.Effects;
using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.FileSource;
using YMM4ColorManagementPlugin.PluginApi.Color;
using System.Diagnostics;
using System.Numerics;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership;
using YMM4ColorManagementPlugin.Rendering.DirectX.Transforms.Encoding;
using YukkuriMovieMaker.Player.Video;
using YMM4ColorManagementPlugin.ColorPipeline.Frames;
using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.ColorPipeline.Projects;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Completion;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Direct3D11;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration;
using YMM4ColorManagementPlugin.Rendering.DirectX.Transforms;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.Integration.Sources.TimelineInputs
{
    /// <summary>標準入力を一度復号し、YMM4 のネイティブ処理を同期的に呼び出します。
    /// 共有フレームの所有者、識別子、符号化ファクトリーは呼び出し側が管理します。</summary>
    internal static partial class NativeSourceInputExecution
    {
        internal static void WithNativeGraph(ISourceOutput original, ID2D1Image image, Action check, Action<ISourceOutput> update)
        {
            var actual = new BorrowedOutput(original, image, check);
            try
            {
                check();
                update(actual);
                check();
            }
            finally { actual.Close(); }
        }
        private static void ProveCleanupConsumer(DirectXTransformOutputLease.Consumer consumer, ExecutionContextStamp context)
        {
            if (consumer.Enqueue(context) != CompositeFrameStatus.Success)
            {
                throw new InvalidOperationException("Native input cleanup query rejected.");
            }

            var timer = Stopwatch.StartNew();
            CompositeFrameStatus status;
            while ((status = consumer.Poll(context)) == CompositeFrameStatus.Busy)
            {
                if (timer.Elapsed > TimeSpan.FromSeconds(10))
                {
                    throw new TimeoutException("Native input cleanup query pending.");
                }

                Thread.Yield();
            }
            if (status != CompositeFrameStatus.Success)
            {
                throw new InvalidOperationException("Native input cleanup query failed: " + status);
            }
        }
        private static readonly object failedReturnGate = new();
        private static readonly HashSet<IDisposable> failedReturns = [];
        private static void ReturnOwned(IDisposable? resource, List<Exception> failures, Action<IDisposable>? returnForTests = null)
        {
            if (resource is null)
            {
                return;
            }

            try
            {
                if (returnForTests is null)
                {
                    resource.Dispose();
                }
                else
                {
                    returnForTests(resource);
                }
            }
            catch (Exception error)
            {
                failures.Add(error);
                lock (failedReturnGate)
                {
                    failedReturns.Add(resource);
                }
            }
        }
        internal static long CompletedAliasesForTests, ProducerQueriesForTests;
        internal static bool DisableCompletedAliasesForTests;
        internal static int FailedReturnCountForTests
        {
            get
            {
                lock (failedReturnGate)
                {
                    return failedReturns.Count;
                }
            }
        }
        private sealed class Participant : IManagedEffectParticipant
        {
            private readonly ManagedEffectUpdateGate gate = new();
            internal IManagedEffectTransaction Transaction = null!;
            internal ManagedEffectUpdateScope Scope = null!;
            public IManagedEffectUpdateScope BeginManagedUpdate(IManagedEffectTransaction transaction)
            {
                Transaction = transaction;
                Scope = gate.Begin(transaction);
                return Scope;
            }
        }
        /// <summary>既に準備した復号結果を、元のネイティブエフェクトループ内で同期的に借用します。
        /// この借用で新たなフレーム所有権や GPU の完了証明は発行しません。</summary>
        internal sealed class DecodedBorrow(FrameStateOwner frames, FrameSourceHandle source, FrameExecutionToken token,
            DirectXTransformOutputLease producer, EffectColorState color, Action check)
        {
            private readonly int thread = Environment.CurrentManagedThreadId;
            private bool open = true;
            internal EffectColorState Color { get; } = color;
            internal ColorFrameInfo Info { get; } = producer.Info;
            internal void RequireCurrent()
            {
                if (!open || thread != Environment.CurrentManagedThreadId)
                {
                    throw new InvalidOperationException("Decoded native effect borrow escaped its original Update.");
                }

                check();
                if (!open || !frames.IsCurrent(source, token) || !FrameBorrow.Matches(Info, producer.Info))
                {
                    throw new InvalidOperationException("Decoded native effect producer changed.");
                }
            }
            internal RetainedSharedFrameInput RetainProducer()
            {
                RequireCurrent();
                var retained = frames.RetainSharedInput(source, token, producer.Use, Info);
                try
                {
                    RequireCurrent();
                    return retained;
                }
                catch (Exception error) { try { retained.Dispose(); } catch (Exception cleanup) { throw new AggregateException(error, cleanup); } throw; }
            }
            internal void Close() => open = false;
        }
        internal sealed class Result(DirectXTransformOutputLease output, Task inputClosure, IFrameUpdateHold hold, DirectXTransformOutputLease.Consumer consumer,
            ExecutionContextStamp context, Action check) : IDisposable
        {
            private readonly int thread = Environment.CurrentManagedThreadId;
            private readonly FrameStamp frame = hold.Frame;
            private bool closed, completed;
            internal DirectXTransformOutputLease Output { get; } = output;
            internal Task InputClosure { get; } = inputClosure;
            // 呼び出し側がネイティブルートの Update 全体を終えてから、この完了確認を閉じる。
            internal void CompleteNativeUpdate()
            {
                ObjectDisposedException.ThrowIf(closed, this);
                if (completed)
                {
                    throw new InvalidOperationException("Native input Update already completed.");
                }

                check();
                if (consumer.Enqueue(context) != CompositeFrameStatus.Success)
                {
                    throw new InvalidOperationException("Native input consumer query rejected.");
                }

                var timer = Stopwatch.StartNew();
                CompositeFrameStatus status;
                while ((status = consumer.Poll(context)) == CompositeFrameStatus.Busy)
                {
                    if (timer.Elapsed > TimeSpan.FromSeconds(10))
                    {
                        throw new TimeoutException("Native input consumer query pending.");
                    }

                    Thread.Yield();
                }
                if (status != CompositeFrameStatus.Success)
                {
                    throw new InvalidOperationException("Native input consumer query failed: " + status);
                }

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
                if (thread != Environment.CurrentManagedThreadId || Output.Info.Frame != frame || Output.Info.Context != context
                    || hold.Frame != frame || hold.Context != context || Output.Use is not IFrameUseOwner owner || !owner.IsUpdateHoldOpen(hold)
                    || owner.State is not (FrameUseState.UpdateOpen or FrameUseState.Published))
                {
                    throw new InvalidOperationException("Native input cleanup thread/hold changed.");
                }

                ProveCleanupConsumer(consumer, context);
                completed = true;
            }
            public void Dispose()
            {
                if (closed)
                {
                    return;
                }

                closed = true;
                var failures = new List<Exception>();
                foreach (var resource in new IDisposable[] { consumer, hold, Output })
                {
                    ReturnOwned(resource, failures);
                }

                if (failures.Count != 0)
                {
                    throw new AggregateException("Native input scope cleanup failed.", failures);
                }
            }
        }
        internal static Result ExecuteCanonical(FrameStateOwner frames, FrameSourceHandle source, FrameExecutionToken token, DirectXFrameIdentityOwner identity,
            ID2D1DeviceContext context, ISourceOutput input, DirectXTransformOutputLease borrowedProducer,
            EffectColorState color, Action<ISourceOutput> nativeUpdate, Action requireNativeCurrent,
            Action<DecodedBorrow, ISourceOutput, Action<ISourceOutput>>? executeDecoded = null, bool useProducerImage = false)
        {
            // 配置済みの動画は同じキューの公開面を保持している。ルートの既存の消費確認まで
            // このリースを使い、同じ読み手を覆う中間のマーカーを追加しない。
            var useVideoPlacement = useProducerImage && borrowedProducer.HasVideoPlacementImage;
            if (useProducerImage && !useVideoPlacement)
            {
                IFrameUpdateHold? held = null;
                DirectXCompletionMarker? sourceMarker = null;
                DirectXTransformOutputLease.Consumer? reading = null;
                Result? result = null;
                var errors = new List<Exception>();
                try
                {
                    if (!borrowedProducer.Use.TryHoldUpdate(token.Frame, token.Context, out held))
                    {
                        throw new InvalidOperationException("Canonical imported producer hold unavailable.");
                    }

                    sourceMarker = DirectXCompletionMarker.Acquire(identity, context, reuseResources: true);
                    reading = borrowedProducer.RegisterConsumer(sourceMarker);
                    sourceMarker = null;
                    borrowedProducer.Borrow(context, held!, reading, (image, _) =>
                    {
                        var actual = new BorrowedOutput(input, image, requireNativeCurrent);
                        try
                        {
                            result = ExecuteCanonical(frames, source, token, identity, context, actual, borrowedProducer, color, nativeUpdate, requireNativeCurrent, executeDecoded);
                        }
                        finally { actual.Close(); }
                    });
                    if (reading.Enqueue(token.Context) != CompositeFrameStatus.Success)
                    {
                        throw new InvalidOperationException("Canonical imported producer consumer query rejected.");
                    }

                    var timer = Stopwatch.StartNew();
                    CompositeFrameStatus status;
                    while ((status = reading.Poll(token.Context)) == CompositeFrameStatus.Busy)
                    {
                        if (timer.Elapsed > TimeSpan.FromSeconds(10))
                        {
                            throw new TimeoutException("Canonical imported producer consumer query pending.");
                        }

                        Thread.Yield();
                    }
                    if (status != CompositeFrameStatus.Success)
                    {
                        throw new InvalidOperationException("Canonical imported producer consumer query failed.");
                    }

                    if (result is null)
                    {
                        throw new InvalidOperationException("Canonical imported producer callback omitted.");
                    }
                }
                catch (Exception error) { errors.Add(error); token.Fault("native-canonical-import-failed"); }
                if (errors.Count != 0 && reading is not null)
                {
                    try
                    {
                        ProveCleanupConsumer(reading, token.Context);
                    }
                    catch (Exception cleanup) { errors.Add(cleanup); }
                }

                foreach (var resource in new IDisposable?[] { reading, sourceMarker, held })
                {
                    ReturnOwned(resource, errors);
                }

                if (errors.Count == 0)
                {
                    return result!;
                }

                token.Fault("native-canonical-import-return-failed");
                ReturnOwned(result, errors);
                if (errors.Count == 1)
                {
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(errors[0]).Throw();
                }

                throw new AggregateException("Canonical imported producer and return failed.", errors);
            }
            DirectXDerivedFrameInput? derived = null;
            DirectXTransformOutputLease? output = null;
            IFrameUpdateHold? hold = null;
            DirectXCompletionMarker? producer = null, marker = null;
            DirectXTransformOutputLease.Consumer? consumer = null;
            var failures = new List<Exception>();
            Result? accepted = null;
            try
            {
                Check();
                var header = borrowedProducer.Info;
                if (header.Frame != token.Frame || header.Context != token.Context ||
                    (header.RgbSemantics is null ? (header.Stage != FrameStage.CanonicalWorking || !header.PixelEncoding.IsCanonical) :
                        header.Stage is not (FrameStage.ProcessedRgb or FrameStage.WorkingRgb) || header.PixelFormat != PixelFormat.Rgba32Float))
                {
                    throw new InvalidOperationException("Nested input requires its exact staged Canonical producer.");
                }

                using var retained = frames.RetainSharedInput(source, token, borrowedProducer.Use, header);
                if (useVideoPlacement)
                {
                    if (!borrowedProducer.IsIssuedBy(identity, context))
                    {
                        throw new InvalidOperationException("Video placement reader queue changed.");
                    }

                    output = (DirectXTransformOutputLease)retained.TakeLease();
                }
                else
                {
                    var image = input.Output ?? throw new InvalidOperationException("Canonical nested source image absent.");
                    Check();
                    if (!DisableCompletedAliasesForTests && borrowedProducer.CanAliasCompletedGraph(context, header, image))
                    {
                        Interlocked.Increment(ref CompletedAliasesForTests);
                    }
                    else
                    {
                        producer = DirectXCompletionMarker.Acquire(identity, context, reuseResources: true);
                        Interlocked.Increment(ref ProducerQueriesForTests);
                        if (producer.Enqueue(token.Context) != CompositeFrameStatus.Success)
                        {
                            throw new InvalidOperationException("Canonical native producer query rejected.");
                        }

                        var timer = Stopwatch.StartNew();
                        CompositeFrameStatus status;
                        while ((status = producer.Poll(token.Context)) == CompositeFrameStatus.Busy)
                        {
                            if (timer.Elapsed > TimeSpan.FromSeconds(10))
                            {
                                throw new TimeoutException("Canonical native producer query pending.");
                            }

                            Thread.Yield();
                        }
                        if (status != CompositeFrameStatus.Success)
                        {
                            throw new InvalidOperationException("Canonical native producer failed.");
                        }
                    }

                    derived = DirectXDerivedFrameInput.Acquire(identity, context, retained.TakeLease(), header, image,
                        YMM4ColorManagementPlugin.ColorPipeline.Composition.PipelineComposition.CreateFrameUseFactory(), producer, Check, acquireInput: false);
                    output = derived.RetainOutput();
                    frames.StageManagedRetained(source, token, (ITransformOutputLease)output.Retain(), output.Use);
                }
                if (!output.Use.TryHoldUpdate(token.Frame, token.Context, out hold))
                {
                    throw new InvalidOperationException("Nested native input Update hold unavailable.");
                }

                marker = DirectXCompletionMarker.Acquire(identity, context, reuseResources: true);
                consumer = output.RegisterConsumer(marker);
                marker = null;
                output.Borrow(context, hold!, consumer, (converted, _) =>
                {
                    var borrowed = new BorrowedOutput(input, converted, Check);
                    var canonical = new DecodedBorrow(frames, source, token, output, color, Check);
                    var invoked = false;
                    var open = true;
                    var thread = Environment.CurrentManagedThreadId;
                    try
                    {
                        if (executeDecoded is null)
                        {
                            Original(borrowed);
                        }
                        else
                        {
                            executeDecoded(canonical, borrowed, Original);
                        }

                        if (!invoked)
                        {
                            throw new InvalidOperationException("Canonical input skipped native Update.");
                        }

                        Check();
                    }
                    finally { open = false; canonical.Close(); borrowed.Close(); }
                    void Original(ISourceOutput actual)
                    {
                        if (!open || invoked || thread != Environment.CurrentManagedThreadId)
                        {
                            throw new InvalidOperationException("Canonical native callback escaped or repeated.");
                        }

                        canonical.RequireCurrent();
                        invoked = true;
                        nativeUpdate(actual);
                        canonical.RequireCurrent();
                    }
                });
                derived?.Dispose();
                accepted = new Result(output, derived?.Completion ?? Task.CompletedTask, hold!, consumer, token.Context, Check);
                output = null;
                hold = null;
                consumer = null;
            }
            catch (Exception error) { failures.Add(error); token.Fault("native-canonical-input-failed"); }
            finally
            {
                if (failures.Count != 0 && consumer is not null)
                {
                    try
                    {
                        ProveCleanupConsumer(consumer, token.Context);
                    }
                    catch (Exception cleanup) { failures.Add(cleanup); }
                }

                foreach (var resource in new IDisposable?[] { consumer, marker, producer, hold, derived, output })
                {
                    ReturnOwned(resource, failures);
                }
            }
            if (failures.Count == 0)
            {
                return accepted ?? throw new InvalidOperationException("Canonical input result absent.");
            }

            token.Fault("native-canonical-input-return-failed");
            ReturnOwned(accepted, failures);
            if (failures.Count == 1)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failures[0]).Throw();
            }

            throw new AggregateException("Canonical native input and cleanup failed.", failures);
            void Check()
            {
                requireNativeCurrent();
                if (!frames.IsCurrent(source, token) || !identity.IsCurrent(context))
                {
                    throw new InvalidOperationException("Nested native input changed its outer frame/context.");
                }
            }
        }
        internal static Result Execute(FrameStateOwner frames, FrameSourceHandle source, FrameExecutionToken token, DirectXFrameIdentityOwner identity,
            ID2D1DeviceContext context, ISourceOutput input, BindingStamp binding, EffectExecutionStamp effect, NativeSourceInputPreparation preparation,
            ProjectColorDefinitionSnapshot definitions, DirectXColorEncodingFrameFactory factory, Action<ISourceOutput> nativeUpdate, Action requireNativeCurrent, Action<IDisposable>? returnOwnedForTests = null,
            Action<DecodedBorrow, ISourceOutput, Action<ISourceOutput>>? executeDecoded = null, ColorEncodingPlanCache? plans = null, GpuEncodingProgramCache? programs = null)
        {
            ArgumentNullException.ThrowIfNull(input);
            ArgumentNullException.ThrowIfNull(nativeUpdate);
            ArgumentNullException.ThrowIfNull(requireNativeCurrent);
            var program = preparation.Program;
            var acceptedDecodedColor = preparation.Color;
            var actualRgb = preparation.ActualRgb;
            if (program.ResolvedDescription is null)
            {
                throw new NotSupportedException("Stock input requires its resolved RGB interpretation.");
            }

            if (acceptedDecodedColor is not null && acceptedDecodedColor.ContextGeneration != effect.ContextGeneration)
            {
                throw new ArgumentException("Accepted stock color belongs to a different execution context.", nameof(acceptedDecodedColor));
            }

            ID2D1Image? image = null;
            nint pointer = 0;
            Check();
            image = CurrentImage() ?? throw new InvalidOperationException("Stock input image absent.");
            pointer = image.NativePointer;
            Check();
            var raw = NativeSourceFrameInput.Acquire(identity, context, token.Frame, binding, actualRgb?.Pixels ?? program.ResolvedDescription,
                actualRgb?.Encoding ?? ColorEncoding.FromProgram(program.Plan), image, image, "host-stock-input", actualRgb?.RgbSemantics,
                preparation.ActualColor ?? (actualRgb?.RgbSemantics is { } rgb ? RgbFrameDescriptionResolver.Freeze(definitions.View, actualRgb.Encoding, actualRgb.Pixels, rgb) : null));
            DirectXTransformOutputLease? decoded = null;
            ManagedEffectResult? candidate = null;
            IFrameUpdateHold? hold = null;
            DirectXCompletionMarker? marker = null;
            DirectXTransformOutputLease.Consumer? consumer = null;
            var failures = new List<Exception>();
            try
            {
                var prepared = preparation.Working is null ? null : PrepareStockWorkingRgb(raw.Input.Info, effect, preparation.Working, definitions, plans, programs);
                if (prepared is not null)
                {
                    prepared.PreferNativeInputDrawing = preparation.PreferDrawing;
                }

                var participant = new Participant();
                var initial = new EffectColorState(raw.Input.Info.PixelEncoding, new("stock-input", raw.Input.Info.PixelEncoding, true, 1), new([], "stock-input-history"), effect.ContextGeneration);
                candidate = frames.RunManagedUpdate(source, token, effect, raw.Input, initial, null, definitions, participant, () =>
                {
                    Check();
                    var output = prepared is not null ? factory.ExecuteRgb(participant.Transaction, prepared) : actualRgb is null ? factory.ExecuteEncoding(participant.Transaction, program, ColorEncodingDirection.Decode) :
                        factory.ExecuteRgb(participant.Transaction, preparation.SnapshotSourcePixels
                            ? PreparedRgbExecution.MaterializedCopy(participant.Transaction.Input.Info, definitions.View, NumericPixelPolicy.StandardCompatible)
                            : PreparedRgbExecution.ActualIdentity(participant.Transaction.Input.Info, definitions.View, NumericPixelPolicy.StandardCompatible),
                            pollIdentityInputOutsideD2DLock: preparation.PollIdentityInputOutsideD2DLock);
                    participant.Scope.Complete(new(output, acceptedDecodedColor ?? new(ColorEncoding.Canonical, new("decoded-stock-input", ColorEncoding.Canonical, true, 1), initial.MappingHistory, effect.ContextGeneration), new(effect.HostGeneration, effect.OperationGeneration, 1)));
                });
                decoded = (DirectXTransformOutputLease)candidate.Output.Retain();
                var decodedColor = candidate.ColorState;
                frames.StageManagedRetained(source, token, (ITransformOutputLease)decoded.Retain(), decoded.Use);
                candidate.Dispose();
                candidate = null;
                Check();
                if (!decoded.Use.TryHoldUpdate(token.Frame, token.Context, out hold))
                {
                    throw new InvalidOperationException("Native input Update hold unavailable.");
                }

                marker = DirectXCompletionMarker.Acquire(identity, context, reuseResources: true);
                consumer = decoded.RegisterConsumer(marker);
                marker = null; // 登録が成功した時点で所有権を引き渡す。
                decoded.Borrow(context, hold!, consumer, (converted, _) =>
                {
                    var borrowed = new BorrowedOutput(input, converted, Check);
                    var decodedBorrow = new DecodedBorrow(frames, source, token, decoded, decodedColor, Check);
                    var invoked = false;
                    var originalOpen = true;
                    var originalThread = Environment.CurrentManagedThreadId;
                    try
                    {
                        Check();
                        if (executeDecoded is null)
                        {
                            Original(borrowed);
                        }
                        else
                        {
                            executeDecoded(decodedBorrow, borrowed, Original);
                        }

                        if (!invoked)
                        {
                            throw new InvalidOperationException("Decoded input did not execute its original native Update.");
                        }

                        Check();
                    }
                    finally { originalOpen = false; decodedBorrow.Close(); borrowed.Close(); }
                    void Original(ISourceOutput replacement)
                    {
                        if (!originalOpen || invoked || originalThread != Environment.CurrentManagedThreadId)
                        {
                            throw new InvalidOperationException("Decoded native original callback escaped, repeated or changed thread.");
                        }

                        decodedBorrow.RequireCurrent();
                        invoked = true;
                        nativeUpdate(replacement);
                        decodedBorrow.RequireCurrent();
                    }
                });
                raw.Dispose();
                Check();
                var result = new Result(decoded, raw.Completion, hold!, consumer, token.Context, Check);
                decoded = null;
                hold = null;
                consumer = null;
                return result;
            }
            catch (Exception error) { failures.Add(error); token.Fault("native-source-input-failed"); }
            finally
            {
                if (failures.Count != 0 && consumer is not null)
                {
                    try
                    {
                        ProveCleanupConsumer(consumer, token.Context);
                    }
                    catch (Exception cleanup) { failures.Add(cleanup); }
                }

                foreach (var resource in new IDisposable?[] { candidate, consumer, marker, hold, raw, decoded })
                {
                    ReturnOwned(resource, failures, returnOwnedForTests);
                }
            }
            if (failures.Count == 1)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failures[0]).Throw();
            }

            throw new AggregateException("Native source input and cleanup failed.", failures);
            void Check()
            {
                requireNativeCurrent();
                RequireFrame("Stock input root is no longer current.");
                if (pointer != 0 && (image!.NativePointer != pointer || CurrentImage()?.NativePointer != pointer))
                {
                    throw new InvalidOperationException("Stock input native image changed.");
                }

                RequireFrame("Stock input root closed during image observation.");
            }
            void RequireFrame(string failure)
            {
                if (frames.IsCurrent(source, token) && identity.IsCurrent(context))
                {
                    return;
                }
                // 画素を再び触る前に、今回のプロジェクト所有者が終了したか確かめる。
                requireNativeCurrent();
                throw new InvalidOperationException(failure);
            }
            ID2D1Image? CurrentImage() => preparation.ReadRgbDrawing is { } read ? read() : input.Output;
        }
        private sealed class BorrowedOutput(ISourceOutput original, ID2D1Image image, Action check) : ISourceOutput
        {
            private bool closed;
            private T Read<T>(Func<T> read)
            {
                ObjectDisposedException.ThrowIf(closed, this);
                check();
                var value = read();
                check();
                ObjectDisposedException.ThrowIf(closed, this);
                return value;
            }
            public ID2D1Image Output => Read(() => image);
            public IVideoEffectProcessor DrawingEffect => Read(() => original.DrawingEffect);
            public Vector2 DrawingOffset => Read(() => original.DrawingOffset);
            public Vector2 Center => Read(() => original.Center);
            public TimeSpan TimeOffset => Read(() => original.TimeOffset);
            public TimeSpan DurationOffset => Read(() => original.DurationOffset);
            public int SourceIndex => Read(() => original.SourceIndex);
            public int SourceCount => Read(() => original.SourceCount);
            internal void Close() => closed = true;
            public void Dispose()
            {
            } // ネイティブソースと呼び出し側が引き続き所有する。
        }
    }
}
