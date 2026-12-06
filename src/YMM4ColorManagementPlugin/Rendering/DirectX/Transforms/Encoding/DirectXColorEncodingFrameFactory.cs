using YMM4ColorManagementPlugin.PluginApi.Bindings;
using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.Color;
using System.Diagnostics;
using SharpGen.Runtime;
using Vortice.Direct2D1;
using Vortice.Direct3D11;
using YMM4ColorManagementPlugin.ColorModel.Catalog;
using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.ColorModel.Presets;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Completion;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Direct3D11;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Retirement;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership;
using YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Transforms.Encoding
{
    /// <summary>生成側と利用側の処理が終わるまで独立して所有されるネイティブスロットです。
    /// 呼び出し側は対象の更新トランザクションと SDK のグラフ生成器を渡します。解析変換は
    /// 正準入力をキャプチャし、明示的な共有恒等変換は検証済みの元グラフを保持します。
    /// いずれも、渡された入力を使ってフレームを特定します。</summary>
    internal sealed class DirectXColorEncodingFrameFactory : IDisposable
    {
        // GPU の実行に必要なフレーム情報をここで受け取る。
        // カラーマネジメント経路では実行時の取得処理と、現在の更新に属するかを確認する二つの検査を維持する。
        private readonly struct ExecutionFacts
        {
            internal readonly IManagedEffectTransaction? Managed;
            private readonly IFrameUpdateReadAuthority? authority;
            private readonly IColorFrame? input;
            private readonly EffectExecutionStamp effect;
            private readonly CancellationToken cancellation;
            internal ExecutionFacts(IManagedEffectTransaction managed)
            {
                ArgumentNullException.ThrowIfNull(managed);
                Managed = managed;
            }
            internal ExecutionFacts(IFrameUpdateReadAuthority authority, IColorFrame input, EffectExecutionStamp effect, CancellationToken cancellation)
            {
                ArgumentNullException.ThrowIfNull(authority);
                ArgumentNullException.ThrowIfNull(input);
                this.authority = authority;
                this.input = input;
                this.effect = effect;
                this.cancellation = cancellation;
            }
            internal IFrameUpdateReadAuthority? Authority => Managed as IFrameUpdateReadAuthority ?? authority;
            internal IColorFrame Input => Managed?.Input ?? input!;
            internal FrameStamp Frame => Managed?.Frame ?? authority!.Frame;
            internal ExecutionContextStamp Context => Managed?.Context ?? authority!.Context;
            internal EffectExecutionStamp Effect => Managed?.Effect ?? effect;
            internal CancellationToken Cancellation => Managed?.Cancellation ?? cancellation;
            internal bool IsCurrent => Managed?.IsCurrent ?? authority!.IsCurrent;
        }
        internal Action<ColorEncodingInputCapture>? ConfigureRawSnapshotForTests;
        internal static Action? BeforeOptionalRawCaptureForTests;
        internal bool CstDiagnosticPixelsOnly
        {
            get; init;
        }
        internal NumericPixelPolicy NumericPolicy { get; init; } = NumericPixelPolicy.StandardCompatible;
        internal bool InlineNumericRecovery { get; init; } = true;
        internal DirectXStaticEffectOutputCache.Budget? RgbStorageBudget
        {
            get; init;
        }
        private DirectXStaticEffectOutputCache.Budget.Claim? idleRgbClaim;
        internal bool DisableCanonicalCompletionReuseForTests
        {
            get; set;
        }
        internal static long SkippedCstPixelValidations;
        internal static long CstProducerQueriesForTests;
        internal static long FusedOrdinaryDrawings;
        internal static long RawSnapshotCompletionReusesForTests;
        private static readonly object retentionGate = new();
        private static readonly HashSet<object> failed = [];
        private static readonly Lazy<GpuEncodingProgram> canonical = new(() =>
        {
            var catalog = SharedColorPresetCatalog.GetBuiltIn();
            return GpuEncodingProgram.GenerateForRuntime(ColorEncodingCompiler.Compile(new ColorDefinitionView(catalog),
                catalog.GetDocument("bt2020-d65-linear").Reference(DefinitionScope.Catalog)));
        });
        private readonly object gate = new();
        private readonly int thread = Environment.CurrentManagedThreadId;
        private readonly DirectXFrameIdentityOwner identity;
        private readonly IFrameUseFactory uses;
        private readonly Func<ID2D1DeviceContext, ID2D1Image, PreparedTransformRequest, ID2D1Image> createGraph;
        private readonly bool allowsMapping;
        private readonly ColorEncodingSlotResources cache;
        private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task Completion => completion.Task;
        // 実行が終わってから完了を観測する。Dispose や RequestHandoff と違い、
        // 公開済みの子が描画者を受け付ける権限は維持される。
        internal Task OutputCleanupCompletion
        {
            get
            {
                lock (gate)
                {
                    return Task.WhenAll(output?.CleanupCompletion ?? Task.CompletedTask, failedInputCleanup ?? Task.CompletedTask);
                }
            }
        }
        private TaskCompletionSource nativeCommit = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task NativeCommitCompletion
        {
            get
            {
                lock (gate)
                {
                    return output?.HandoffCompletion ?? nativeCommit.Task;
                }
            }
        }
        internal bool IsAvailable
        {
            get
            {
                lock (gate)
                {
                    return !closed && !executing && (output is null || output.CleanupCompletion.IsCompletedSuccessfully);
                }
            }
        }
        private ID2D1DeviceContext? context;
        private ID3D11Device1? device;
        private ID3D11DeviceContext1? immediate;
        private ID2D1Multithread? multithread;
        private DirectXTransformOutputLease? output;
        private Task? failedInputCleanup;
        // ネイティブスロットごとに一組を再利用する。出力の利用がすべて終わってから返却する。
        private ColorEncodingInputCapture? idleCapture;
        private ColorEncodingCandidate? idleCandidate;
        private ColorEncodingInputCapture? idleInputCapture;
        private ColorEncodingCandidate? idleInputCandidate;
        private ID2D1Effect? idlePointEffect, idleValidationEffect;
        private string? idlePointOperationKey;
        private DirectXFollowingEncodingBuffers? followingBuffers;
        private ColorEncodingDrawing? idleDrawing;
        private readonly bool supportsDrawing;
        internal static bool DisableSnapshotValidationForTests;
        internal static long SnapshotValidationsForTests;
        internal static Action<ColorEncodingInputCapture, ColorEncodingCandidate>? ValidationCaptureAcceptedForTests;
        internal bool DisableFusedDrawingForTests
        {
            get; set;
        }
        private bool executing, closed, isolated, closureStarted;
        internal Action<ColorEncodingInputCapture, ColorEncodingCandidate>? ConfigureExecutionForTests
        {
            get; set;
        }
        internal Action<ColorEncodingDrawing>? ConfigureDrawingForTests
        {
            get; set;
        }
        internal Action? BeforeReleaseContextForTests
        {
            get; set;
        }
        internal bool DisableValidatedSurfaceReuseForTests
        {
            get; set;
        }
        internal Action<string>? PublicationProbeForTests
        {
            get; set;
        }
        internal Action<DirectXNativeConsumerHold>? ConfigureConsumerForTests
        {
            get; set;
        }
        internal Action<ColorEncodingInputCapture, ColorEncodingCandidate>? ConfigureInputValidationForTests
        {
            get; set;
        }
        internal Action<string>? ValidationBatchProbeForTests
        {
            get; set;
        }
        internal DirectXColorEncodingFrameFactory(DirectXFrameIdentityOwner identity, ID2D1DeviceContext borrowed,
            IFrameUseFactory uses, Func<ID2D1DeviceContext, ID2D1Image, ID2D1Image> createGraph)
            : this(identity, borrowed, uses, WrapIdentity(createGraph), false) { }
        internal DirectXColorEncodingFrameFactory(DirectXFrameIdentityOwner identity, ID2D1DeviceContext borrowed,
            IFrameUseFactory uses, Func<ID2D1DeviceContext, ID2D1Image, PreparedTransformRequest, ID2D1Image> createGraph)
            : this(identity, borrowed, uses, createGraph, true) { }
        private static Func<ID2D1DeviceContext, ID2D1Image, PreparedTransformRequest, ID2D1Image> WrapIdentity(Func<ID2D1DeviceContext, ID2D1Image, ID2D1Image> graph)
        {
            ArgumentNullException.ThrowIfNull(graph);
            return (context, image, _) => graph(context, image);
        }
        private DirectXColorEncodingFrameFactory(DirectXFrameIdentityOwner identity, ID2D1DeviceContext borrowed,
            IFrameUseFactory uses, Func<ID2D1DeviceContext, ID2D1Image, PreparedTransformRequest, ID2D1Image> createGraph, bool allowsMapping)
        {
            ArgumentNullException.ThrowIfNull(identity);
            ArgumentNullException.ThrowIfNull(uses);
            ArgumentNullException.ThrowIfNull(createGraph);
            this.identity = identity;
            this.uses = uses;
            this.createGraph = createGraph;
            this.allowsMapping = allowsMapping;
            cache = new(identity);
            nativeCommit.TrySetResult(); // 未使用のスロットには、この実行が発行したコマンドがない。
            try
            {
                context = identity.RetainContext(borrowed);
                using var d2d = context.Device;
                using var d2d2 = d2d.QueryInterface<ID2D1Device2>();
                using var dxgi = d2d2.DxgiDevice;
                device = dxgi.QueryInterface<ID3D11Device1>();
                var formatSupport = device.CheckFeatureFormatSupport2(Vortice.DXGI.Format.R16G16B16A16_Float);
                supportsDrawing = (formatSupport & (FormatSupport2.UnorderedAccessViewTypedLoad | FormatSupport2.UnorderedAccessViewTypedStore)) == (FormatSupport2.UnorderedAccessViewTypedLoad | FormatSupport2.UnorderedAccessViewTypedStore)
                    && (device.CheckFormatSupport(Vortice.DXGI.Format.R16G16B16A16_Float) & FormatSupport.RenderTarget) != 0;
                using var queue = device.ImmediateContext;
                immediate = queue.QueryInterface<ID3D11DeviceContext1>();
                using var factory = context.Factory;
                multithread = factory.QueryInterface<ID2D1Multithread>();
                if (!multithread.MultithreadProtected)
                {
                    throw new InvalidOperationException("A protected native factory is required.");
                }

                using var d3dProtection = immediate.QueryInterface<ID3D11Multithread>();
                if (!d3dProtection.GetMultithreadProtected())
                {
                    throw new InvalidOperationException("A protected native queue is required.");
                }
            }
            catch (Exception failure)
            {
                try
                {
                    ReleaseContext();
                }
                catch (Exception cleanup) { lock (retentionGate) { failed.Add(this); } throw new AggregateException(failure, cleanup); }
                throw;
            }
        }
        internal DirectXTransformOutputLease Execute(IManagedEffectTransaction tx, PreparedTransformRequest request, GpuEncodingProgram canonicalProgram)
        {
            ArgumentNullException.ThrowIfNull(request);
            return ExecuteCore(new ExecutionFacts(tx), request, canonicalProgram, false);
        }
        internal DirectXTransformOutputLease ExecuteSharedIdentity(IManagedEffectTransaction tx, GpuEncodingProgram canonicalProgram, bool normalizeTransparentAlpha = false)
            => ExecuteCore(new ExecutionFacts(tx), null, canonicalProgram, true, normalizeTransparentAlpha: normalizeTransparentAlpha);
        internal DirectXTransformOutputLease ExecuteFormatIdentity(IManagedEffectTransaction tx, GpuEncodingProgram validationProgram, bool normalizeTransparentAlpha = false)
            => ExecuteCore(new ExecutionFacts(tx), null, validationProgram, true, normalizeTransparentAlpha: normalizeTransparentAlpha, preserveRepresentation: true);
        internal DirectXTransformOutputLease ExecutePointOperation(IManagedEffectTransaction tx, GpuEncodingProgram program,
            string operationKey, Func<ID2D1Effect> createEffect, Action<ID2D1Effect> configureEffect, DirectXFollowingEncodingRequest? following = null, bool sampleLocalSnapshotValidation = false)
            => ExecuteCore(new ExecutionFacts(tx), null, program, true, createPointEffect: createEffect, configurePointEffect: configureEffect, pointOperationKey: operationKey, following: following, sampleLocalSnapshotValidation: sampleLocalSnapshotValidation);
        internal DirectXTransformOutputLease ExecuteInitialPointOperation(IManagedEffectTransaction tx, GpuEncodingProgram program,
            string operationKey, Func<ID2D1Effect> createEffect, Action<ID2D1Effect> configureEffect, DirectXFollowingEncodingRequest? following = null)
        {
            if (!CanExecutePointOperation(tx.Input.Info))
            {
                throw new NotSupportedException("Initial point batch requires full integer Canonical geometry.");
            }

            return ExecuteCore(new ExecutionFacts(tx), null, program, true, createPointEffect: createEffect, configurePointEffect: configureEffect,
                pointOperationKey: operationKey, validatePointInput: true, following: following);
        }
        // 正準色のサブグラフは、ネイティブ側が次に更新する前に不変のスナップショットにする。
        // 共有恒等変換の場合は、借用した元グラフを保持する。
        internal DirectXTransformOutputLease ExecuteCanonicalCopy(IManagedEffectTransaction tx, GpuEncodingProgram canonicalProgram)
            => ExecuteCore(new ExecutionFacts(tx), null, canonicalProgram, false, canonicalCopy: true);
        internal DirectXTransformOutputLease ExecuteEncoding(IManagedEffectTransaction tx, GpuEncodingProgram program,
            ColorEncodingDirection direction, bool normalizeTransparentAlpha = false, DirectXFollowingEncodingBuffers.Claim? prepared = null)
        {
            ArgumentNullException.ThrowIfNull(tx);
            ArgumentNullException.ThrowIfNull(program);
            var encodedDescription = program.ResolvedDescription ?? throw new NotSupportedException("Encoding execution requires a jointly resolved RGB interpretation.");
            var header = tx.Input.Info;
            if (program.InitialDecoder is { } initial)
            {
                if (direction != ColorEncodingDirection.Decode || normalizeTransparentAlpha
                    || !header.PixelEncoding.Equals(ColorEncoding.FromProgram(initial.Plan)) || header.Encoding != initial.ResolvedDescription
                    || header.Stage is not (FrameStage.OutputEncodedRgb or FrameStage.PreviewDeliveryRgb or FrameStage.DecodedSourceRgb)
                    || header.SemanticBounds != header.RasterBounds || header.DrawingBounds != header.RasterBounds || header.LayoutBounds != header.RasterBounds)
                {
                    throw new NotSupportedException("Encoded reinterpret execution requires exact full encoded RGB storage.");
                }

                return ExecuteCore(new ExecutionFacts(tx), null, program, false, direction, encodedDescription);
            }
            if (program.ConversionDecoder is { } decoder)
            {
                if (direction != ColorEncodingDirection.Encode || !program.HasInverse || normalizeTransparentAlpha
                    || !header.PixelEncoding.Equals(ColorEncoding.FromProgram(decoder.Plan)) || header.Encoding != decoder.ResolvedDescription
                    || header.Stage is not (FrameStage.OutputEncodedRgb or FrameStage.PreviewDeliveryRgb or FrameStage.DecodedSourceRgb)
                    || header.SemanticBounds != header.RasterBounds || header.DrawingBounds != header.RasterBounds)
                {
                    throw new NotSupportedException("Conversion execution requires an exact encoded RGB surface.");
                }

                return ExecuteCore(new ExecutionFacts(tx), null, program, false, direction, encodedDescription);
            }
            if (program.ReinterpretEncoder is not null)
            {
                if (direction != ColorEncodingDirection.Decode || !header.PixelEncoding.IsCanonical || header.Stage != FrameStage.CanonicalWorking
                    || header.SemanticBounds != header.RasterBounds || header.DrawingBounds != header.RasterBounds)
                {
                    throw new NotSupportedException("Reinterpret execution requires an exact full Canonical surface.");
                }

                if (normalizeTransparentAlpha)
                {
                    throw new NotSupportedException("ordinary-reinterpret-unsupported");
                }

                return ExecuteCore(new ExecutionFacts(tx), null, program, false, direction, encodedDescription);
            }
            if (!Enum.IsDefined(direction) || direction == ColorEncodingDirection.Encode && !program.HasInverse ||
                encodedDescription.Matrix != ColorMatrix.IdentityRgb || encodedDescription.Range != ColorRange.FloatUnbounded ||
                encodedDescription.Alpha != AlphaMode.Premultiplied || !encodedDescription.RejectsNonFinite || encodedDescription.UnitNits is null ||
                (direction == ColorEncodingDirection.Decode
                    ? !header.PixelEncoding.Equals(ColorEncoding.FromProgram(program.Plan)) || header.Stage is not (FrameStage.OutputEncodedRgb or FrameStage.PreviewDeliveryRgb or FrameStage.DecodedSourceRgb) || header.Encoding != encodedDescription
                    : !header.PixelEncoding.IsCanonical || header.Stage != FrameStage.CanonicalWorking))
            {
                throw new NotSupportedException("Encoding execution requires explicit absolute RGB interpretation and matching numerical plan.");
            }

            return ExecuteCore(new ExecutionFacts(tx), null, program, false, direction, encodedDescription, normalizeTransparentAlpha: normalizeTransparentAlpha, prepared: prepared);
        }
        internal static long RgbConversionsForTests, RgbIdentitiesForTests, RgbLegacyExitsForTests, RgbLegacyUpgradesForTests;
        internal static long DeferredLegacyAdaptersForTests, DeferredLegacyDrawingsCreatedForTests;
        internal static long IndependentRgbMaterializationsForTests;
        internal static long MaterializedRgbSnapshotsForTests;
        internal static Action<FrameBounds, FrameBounds>? IndependentRgbLayoutProbeForTests;
        internal static Action<FrameBounds, FrameBounds>? IndependentRgbOriginalLayoutProbeForTests;
        internal DirectXTransformOutputLease ExecuteRgb(IManagedEffectTransaction transaction, PreparedRgbExecution prepared)
            => ExecuteRgb(new ExecutionFacts(transaction), prepared);
        internal DirectXTransformOutputLease ExecuteRgb(IManagedEffectTransaction transaction, PreparedRgbExecution prepared, bool pollIdentityInputOutsideD2DLock)
            => ExecuteRgb(new ExecutionFacts(transaction), prepared, pollIdentityInputOutsideD2DLock);
        private DirectXTransformOutputLease ExecuteRgb(ExecutionFacts transaction, PreparedRgbExecution prepared,
            bool pollIdentityInputOutsideD2DLock = false, bool queueRoot = false)
        {
            if (prepared.Program is null && !prepared.IsAlias)
            {
                throw new NotSupportedException("rgb-conversion-requires-two-table-stages");
            }

            if (prepared.NumericPolicy != NumericPolicy || !FrameBorrow.Matches(transaction.Input.Info, prepared.Source))
            {
                throw new InvalidOperationException("rgb-preparation-or-policy-changed");
            }

            var result = ExecuteCore(transaction, null, prepared.Program!, prepared.IsAlias && !prepared.Materialize, prepared.Direction,
                rgb: prepared, pollIdentityInputOutsideD2DLock: pollIdentityInputOutsideD2DLock, queueRoot: queueRoot);
            Interlocked.Increment(ref RgbConversionsForTests);
            if (prepared.IsAlias)
            {
                Interlocked.Increment(ref RgbIdentitiesForTests);
            }

            if (prepared.LegacyExit)
            {
                Interlocked.Increment(ref RgbLegacyExitsForTests);
            }

            if (prepared.LegacyInputUpgrade)
            {
                Interlocked.Increment(ref RgbLegacyUpgradesForTests);
            }

            return result;
        }
        // 任意の再利用では、フレーム取引の外で実描画面を確保する。
        // GPU に未投入なので、メモリ不足時は元のライブグラフを利用できる。
        internal bool TryPrepareOptionalRawCapture(FrameRasterGeometry geometry)
        {
            lock (gate)
            {
                if (closed || executing || idleCapture is not null || thread != Environment.CurrentManagedThreadId)
                {
                    throw new InvalidOperationException("Optional raw capture requires its own idle slot.");
                }
            }
            var owner = multithread!;
            owner.Enter();
            ColorEncodingInputCapture? candidate = null;
            try
            {
                BeforeOptionalRawCaptureForTests?.Invoke();
                candidate = ColorEncodingInputCapture.Create(device!, context!, geometry, identity);
                candidate.PrepareCaptureSurface(context!);
                idleCapture = candidate;
                candidate = null;
                return true;
            }
            catch (Exception error) when (IsAllocationFailure(error) && !device!.DeviceRemovedReason.Failure)
            {
                return false;
            }
            finally
            {
                try
                {
                    candidate?.Dispose();
                }
                finally { owner.Leave(); }
            }
        }

        internal static bool IsAllocationFailure(Exception error)
            => error is OutOfMemoryException || error.HResult == unchecked((int)0x8007000E);

        internal DirectXTransformOutputLease ExecuteCapture(IFrameUpdateReadAuthority authority, IColorFrame input, EffectExecutionStamp effect,
            GpuEncodingProgram? canonicalProgram, PreparedRgbExecution? rgb, CancellationToken cancellation = default, bool queueRoot = false)
        {
            var execution = new ExecutionFacts(authority, input, effect, cancellation);
            if (!effect.IsValid)
            {
                throw new ArgumentException("Internal capture requires an issued operation.");
            }

            if (rgb is null)
            {
                return ExecuteCore(execution, null, canonicalProgram!, false, canonicalCopy: true);
            }

            if (!rgb.Materialize || !rgb.IsAlias)
            {
                throw new ArgumentException("Internal capture preserves its input representation.");
            }

            return ExecuteRgb(execution, rgb, queueRoot: queueRoot);
        }

        internal DirectXTransformOutputLease ExecuteConvertedCapture(IFrameUpdateReadAuthority authority, IColorFrame input,
            EffectExecutionStamp effect, PreparedRgbExecution conversion)
        {
            if (!effect.IsValid || input.Info.Stage != FrameStage.WorkingRgb || conversion.IsAlias ||
                conversion.Request is not
                {
                    Stage: FrameStage.ProcessedRgb, PixelFormat: PixelFormat.Rgba32Float,
                    Precision: DrawPrecision.Float32, Semantics.Luminance: RgbLuminanceState.Absolute
                })
            {
                throw new ArgumentException("Converted capture requires Working RGB and its exact absolute RGB destination.");
            }

            conversion.PreferNativeInputDrawing = true;
            return ExecuteRgb(new ExecutionFacts(authority, input, effect, default), conversion);
        }
        private DirectXTransformOutputLease ExecuteCore(ExecutionFacts tx, PreparedTransformRequest? request, GpuEncodingProgram canonicalProgram, bool sharedIdentity,
            ColorEncodingDirection? encodingDirection = null, PixelEncoding? encodedDescription = null, bool canonicalCopy = false,
            Func<ID2D1Effect>? createPointEffect = null, Action<ID2D1Effect>? configurePointEffect = null, string? pointOperationKey = null, bool normalizeTransparentAlpha = false,
            bool validatePointInput = false, DirectXFollowingEncodingRequest? following = null, DirectXFollowingEncodingBuffers.Claim? prepared = null, bool sampleLocalSnapshotValidation = false,
            bool preserveRepresentation = false, PreparedRgbExecution? rgb = null, bool pollIdentityInputOutsideD2DLock = false, bool queueRoot = false)
        {
            if (rgb?.IsAlias != true)
            {
                ArgumentNullException.ThrowIfNull(canonicalProgram);
            }

            tx.Cancellation.ThrowIfCancellationRequested();
            var authority = tx.Authority;
            if (authority is null || tx.Input is not DirectXFrameInputLease input
                || rgb is not null && (!rgb.LegacyInputUpgrade && (!RgbFrameContract.IsStage(input.Info.Stage) || input.Info.RgbSemantics is null)
                    || input.Info.PixelFormat is not (PixelFormat.Rgba16Float or PixelFormat.Rgba32Float) || !input.Info.IsPremultiplied
                    || !tx.IsCurrent || !authority.IsCurrent || input.Info.Frame != tx.Frame || input.Info.Context != tx.Context
                    || tx.Frame.Domain is not (ExecutionDomain.Preview or ExecutionDomain.Export))
                || rgb is null && (
                (encodingDirection is null && !sharedIdentity && !canonicalCopy && (!IsCanonicalRequest(request!, allowsMapping)
                    || (request!.ExecutionDomain == ExecutionDomain.EffectPreview ? tx.Frame.Domain != ExecutionDomain.Preview : tx.Frame.Domain != ExecutionDomain.Export)))
                || ((sharedIdentity || canonicalCopy || encodingDirection is not null) && tx.Frame.Domain is not (ExecutionDomain.Preview or ExecutionDomain.Export))
                || !tx.IsCurrent || !authority.IsCurrent || (encodingDirection is null && !preserveRepresentation && (input.Info.Stage != FrameStage.CanonicalWorking || !input.Info.PixelEncoding.IsCanonical))
                || (encodingDirection is null && !sharedIdentity && !canonicalCopy && !allowsMapping && input.Info.Transport != ImageTransport.MaterializedSurface) || input.Info.Precision != DrawPrecision.Float16
                || (encodingDirection is null && !IsCanonicalProgram(canonicalProgram))))
            {
                tx.Cancellation.ThrowIfCancellationRequested();
                throw new NotSupportedException("This native slot requires an issued Canonical transaction with supported transport and execution contract.");
            }
            lock (gate)
            {
                if (closed || executing || Environment.CurrentManagedThreadId != thread || (output is not null && !output.CleanupCompletion.IsCompletedSuccessfully))
                {
                    throw new InvalidOperationException("Native slot is closed, occupied or on a foreign thread.");
                }

                executing = true;
                output = null;
                nativeCommit = new(TaskCreationOptions.RunContinuationsAsynchronously);
            }
            var storage = new Storage(this);
            IColorFrame? retained = null;
            DirectXNativeConsumerHold? consumer = null;
            DirectXCompletionMarker? marker = null;
            var consumerProven = false;
            var consumerReturnAttempted = false;
            DirectXFrameRetirement.Barrier? barrier = null;
            DirectXTransformOutputLease? candidateOutput = null;
            ColorEncodingValidationBatch? validationBatch = null;
            var independentMaterialization = false;
            var capturedRgbSnapshot = false;
            var queuedRgbSnapshot = false;
            ID2D1Image? rawSnapshotGraph = null;
            try
            {
                retained = FrameBorrow.RetainExact(input);
                Check();
                barrier = new(input);
                Check();
                marker = DirectXCompletionMarker.Acquire(identity, context!, reuseResources: true);
                consumer = tx.Managed is { } managed ? DirectXNativeConsumerHold.AcquireManagedInput(managed, marker)
                    : DirectXNativeConsumerHold.AcquireImage(input, marker, authority, tx.Cancellation);
                marker = null;
                ConfigureConsumerForTests?.Invoke(consumer);
                var protection = multithread!;
                protection.Enter();
                try
                {
                    var header = input.Info;
                    var geometry = new FrameRasterGeometry(header.SemanticBounds, header.DrawingBounds, header.LayoutBounds);
                    // 検証済みの恒等変換でも所有権を移す。出力の完了が不明なら、生成器のコンテキストを切り離す前に
                    // スロット内で既に利用を終えたバッファーも閉じるか隔離する。
                    lock (gate)
                    {
                        storage.Capture = idleCapture;
                        storage.Candidate = idleCandidate;
                        // 容量枠は未使用または利用終了後の保管領域に適用する。
                        // スロットを再稼働させるときは枠を返し、別の完了済みスロットを
                        // 容量制限付きの待機キャッシュに入れられるようにする。バッファーと
                        // 生成・利用の完了管理は保管領域が引き続き保持する。
                        idleRgbClaim?.Complete();
                        idleRgbClaim = null;
                        storage.InputCapture = idleInputCapture;
                        storage.InputCandidate = idleInputCandidate;
                        storage.PointEffect = idlePointEffect;
                        storage.ValidationEffect = idleValidationEffect;
                        idleValidationEffect = null;
                        storage.Drawing = idleDrawing;
                        idleDrawing = null;
                        storage.PointOperationKey = idlePointOperationKey;
                        idleCapture = null;
                        idleCandidate = null;
                        idlePointEffect = null;
                        idlePointOperationKey = null;
                        idleInputCapture = null;
                        idleInputCandidate = null;
                    }
                    DirectXValidatedSurface? validatedOutput = null;
                    DirectXValidatedGraph? validatedGraph = null;
                    DirectXCstOwnedGraph? cstOwnedGraph = null;
                    var skipCstPixels = !preserveRepresentation && CstDiagnosticPixelsOnly && NumericPolicy == NumericPixelPolicy.Strict;
                    var transparentCanvas = canonicalCopy && header.Provenance == "native-empty-canonical-canvas-input"
                        || rgb?.Materialize == true && header.Provenance == "native-empty-rgb-canvas-input"
                        || header.Provenance == "native-empty-effect-input";
                    var preserveSharedGraph = sharedIdentity && !transparentCanvas;
                    var skipPixelValidation = skipCstPixels && preserveSharedGraph && !normalizeTransparentAlpha;
                    consumer.BorrowValidatedRetiringFailure(context!, (image, layout, validatedInput) =>
                    {
                        if (rgb is null && NumericPolicy == NumericPixelPolicy.Strict && validatedInput is { WasNumericallyScanned: false })
                        {
                            validatedInput = null;
                        }

                        var graphProof = input.GetValidatedGraph(context!, image);
                        var ownedCstGraph = input.GetCstOwnedGraph(context!, image);
                        // 実体化を要求された場合は、呼び出しに固有の不変なキャプチャを作る。
                        // 有効なサーフェスやグラフの証明付きで入力を借用した場合も同様に扱う。
                        if (DisableValidatedSurfaceReuseForTests)
                        {
                            validatedInput = null;
                            graphProof = null;
                        }
                        if (!skipPixelValidation && validatePointInput && validatedInput is null && graphProof is null)
                        {
                            if (storage.InputCapture is not null && !SameGeometry(storage.InputCapture.Geometry, geometry))
                            {
                                storage.InputCandidate!.Dispose();
                                storage.InputCandidate = null;
                                storage.InputCapture.Dispose();
                                storage.InputCapture = null;
                            }
                            if (storage.InputCapture is null)
                            {
                                storage.InputCapture = ColorEncodingInputCapture.Create(device!, context!, geometry, identity);
                                storage.InputCapture.BindContextsForReuse(context!, immediate!);
                                storage.InputCandidate = ColorEncodingCandidate.Create(device!, context!, geometry.StorageWidth, geometry.StorageHeight, knownIdentity: identity);
                            }
                            ConfigureInputValidationForTests?.Invoke(storage.InputCapture, storage.InputCandidate!);
                            Check();
                            var inputResources = cache.Acquire(device!, identity.Stamp.DeviceGeneration, canonicalProgram, ColorEncodingDirection.Decode, true,
                                validationOnly: true, numericPolicy: NumericPolicy);
                            if (NumericPolicy == NumericPixelPolicy.Strict)
                            {
                                validationBatch = new(immediate!);
                                validationBatch.Submit(context!, image, storage.InputCapture, storage.InputCandidate!, inputResources);
                                ValidationBatchProbeForTests?.Invoke("input-submitted");
                                Check();
                            }
                            else
                            {
                                storage.InputCapture.Capture(context!, immediate!, image);
                                storage.InputCandidate!.Execute(immediate!, inputResources, storage.InputCapture.InputView, tx.Cancellation);
                                if (storage.InputCandidate.RecoveredPixelFlags != 0)
                                {
                                    storage.InputCandidate.ResetAfterRetirement();
                                    var materializer = cache.Acquire(device!, identity.Stamp.DeviceGeneration, canonicalProgram, ColorEncodingDirection.Decode, true, numericPolicy: NumericPolicy);
                                    storage.InputCandidate.Execute(immediate!, materializer, storage.InputCapture.InputView, tx.Cancellation);
                                    storage.InputCapture.PositionOutput(context!, immediate!, storage.InputCandidate.Image, tx.Cancellation);
                                    image = storage.InputCapture.PositionedImage;
                                }
                            }
                        }
                        ID2D1Image? validationImage = null;
                        var snapshot = !skipPixelValidation && sampleLocalSnapshotValidation && !DisableSnapshotValidationForTests
                            ? graphProof?.TryBorrowSnapshot(context!, header, image) : null;
                        if (createPointEffect is not null)
                        {
                            if (storage.PointEffect is not null && storage.PointOperationKey != pointOperationKey)
                            {
                                storage.PointEffect.Dispose();
                                storage.PointEffect = null;
                                storage.ValidationEffect?.Dispose();
                                storage.ValidationEffect = null;
                            }
                            storage.PointEffect ??= createPointEffect() ?? throw new InvalidOperationException("Point effect absent.");
                            storage.PointOperationKey = pointOperationKey;
                            configurePointEffect!(storage.PointEffect);
                            Check();
                            storage.PointEffect.SetInput(0, image, true);
                            storage.PointGraph = storage.PointEffect.Output;
                            image = storage.PointGraph;
                            if (snapshot is not null)
                            {
                                storage.ValidationEffect ??= createPointEffect() ?? throw new InvalidOperationException("Validation point effect absent.");
                                if (storage.ValidationEffect.NativePointer == storage.PointEffect.NativePointer)
                                {
                                    throw new InvalidOperationException("Validation point effect must be independent of the public graph.");
                                }

                                configurePointEffect!(storage.ValidationEffect);
                                Check();
                                storage.ValidationEffect.SetInput(0, snapshot, true);
                                storage.ValidationGraph = storage.ValidationEffect.Output;
                                validationImage = storage.ValidationGraph;
                                Interlocked.Increment(ref SnapshotValidationsForTests);
                            }
                            var bounds = context!.GetImageLocalBounds(image);
                            if (new FrameBounds(bounds.Left, bounds.Top, bounds.Right, bounds.Bottom) != header.DrawingBounds)
                            {
                                throw new InvalidOperationException("Point effect changed drawing geometry.");
                            }
                            // 新しい画素値はこの後の処理で検証する。
                            validatedInput = null;
                            graphProof = null;
                            ownedCstGraph = null;
                            Check();
                        }
                        if (DisableValidatedSurfaceReuseForTests)
                        {
                            validatedInput = null;
                            graphProof = null;
                        }
                        if (prepared is not null && !(encodingDirection == ColorEncodingDirection.Encode && normalizeTransparentAlpha
                            && prepared.Matches(tx.Managed!, context!, immediate!, image, canonicalProgram, NumericPolicy, InlineNumericRecovery && NumericPolicy == NumericPixelPolicy.StandardCompatible)))
                        {
                            // 代替出力を作る前に、使わなかった要求の利用を終了する。
                            // 片付けの失敗も、この実行の例外処理で扱う。
                            var unused = prepared;
                            prepared = null;
                            unused.Dispose();
                        }
                        var validatedRgbAlias = rgb is { IsAlias: true, Materialize: false, NumericStorage: ColorEncodingNumericStorage.Rgb32 };
                        if (rgb is { IsAlias: true, Materialize: true, NumericStorage: ColorEncodingNumericStorage.Rgb32 })
                        {
                            // 必須の RGBv2 スナップショットは生の FP32 画素を固定する。値域は後段で検証する。
                            storage.Candidate?.Dispose();
                            storage.Candidate = null;
                            if (storage.Capture is not null && !SameGeometry(storage.Capture.Geometry, geometry))
                            {
                                storage.Capture.Dispose();
                                storage.Capture = null;
                            }
                            storage.Capture ??= ColorEncodingInputCapture.Create(device!, context!, geometry, identity);
                            storage.Capture.BindContextsForReuse(context!, immediate!);
                            ConfigureRawSnapshotForTests?.Invoke(storage.Capture);
                            Check();
                            if (transparentCanvas)
                            {
                                storage.Capture.CaptureTransparentCanvas(context!, immediate!, image, tx.Cancellation);
                            }
                            else if (queueRoot)
                            {
                                storage.Capture.CaptureQueued(context!, immediate!, image);
                                queuedRgbSnapshot = true;
                            }
                            else
                            {
                                storage.Capture.Capture(context!, immediate!, image, tx.Cancellation);
                            }

                            rawSnapshotGraph = (queuedRgbSnapshot
                                    ? storage.Capture.BorrowQueuedRootSnapshot(context!, immediate!)
                                    : storage.Capture.TryBorrowValidationSnapshot(context!, storage.Capture.SubmissionEpoch))
                                ?? throw new InvalidOperationException("rgb-raw-snapshot-resource-mismatch");
                            capturedRgbSnapshot = true;
                            preserveSharedGraph = false;
                            Interlocked.Increment(ref MaterializedRgbSnapshotsForTests);
                        }
                        else if (prepared is not null && encodingDirection == ColorEncodingDirection.Encode && normalizeTransparentAlpha
                            && prepared.Matches(tx.Managed!, context!, immediate!, image, canonicalProgram, NumericPolicy, InlineNumericRecovery && NumericPolicy == NumericPixelPolicy.StandardCompatible))
                        {
                            storage.Candidate?.Dispose();
                            storage.Candidate = null;
                            storage.Capture?.Dispose();
                            storage.Capture = null;
                            storage.FollowingOwned = prepared;
                            prepared = null;
                            storage.Capture = storage.FollowingOwned.Capture;
                            storage.Candidate = storage.FollowingOwned.Candidate;
                            ConfigureExecutionForTests?.Invoke(storage.Capture, storage.Candidate);
                            Check();
                            storage.FollowingOwned.Accept(immediate!, tx.Cancellation);
                            preserveSharedGraph = false;
                            storage.Capture.PositionOutput(context!, immediate!, storage.Candidate.Image, tx.Cancellation);
                            validatedOutput = DirectXValidatedSurface.TryCreate(storage.Capture, storage.Candidate, storage.Capture.PositionedImage);
                        }
                        else if (sharedIdentity && validatedInput is not null)
                        {
                            validatedOutput = validatedInput;
                        }
                        else if (sharedIdentity && graphProof is not null)
                        {
                            validatedGraph = graphProof;
                        }
                        else if (skipCstPixels && preserveSharedGraph && !normalizeTransparentAlpha && ownedCstGraph is not null)
                        {
                            cstOwnedGraph = ownedCstGraph;
                        }
                        else if (rgb is { LegacyExit: true, DeferLegacy: true, Materialize: false, LinearMappingSource: null } &&
                            header.Stage == FrameStage.WorkingRgb && header.PixelFormat == PixelFormat.Rgba32Float && header.Precision == DrawPrecision.Float32 &&
                            NumericPolicy == NumericPixelPolicy.StandardCompatible && validatedInput is not null &&
                            new[] { rgb.Before.Transfer.Red, rgb.Before.Transfer.Green, rgb.Before.Transfer.Blue }.All(curve => curve.Kind == ChannelCurveKind.ScalarAst))
                        {
                            if (storage.Drawing is not null && !ReferenceEquals(storage.Drawing.DeferredDecodePlan, rgb.Before))
                            {
                                storage.Drawing.Dispose();
                                storage.Drawing = null;
                            }
                            if (storage.Drawing is null)
                            {
                                storage.Drawing = new(context!, GpuEncodingProgram.GenerateRgbDecode(rgb.Before), ColorEncodingDirection.Decode,
                                    "deferred-working-decode", inlineRecovery: true, storagePolicy: ColorEncodingNumericStorage.Rgb32To16)
                                {
                                    DeferredDecodePlan = rgb.Before
                                };
                                Interlocked.Increment(ref DeferredLegacyDrawingsCreatedForTests);
                            }
                            storage.Drawing.Effect.SetInput(0, image, true);
                            storage.PointGraph = storage.Drawing.Effect.Output;
                            image = storage.PointGraph;
                            preserveSharedGraph = true;
                            validatedOutput = null;
                            validatedGraph = null;
                            graphProof = null;
                            Interlocked.Increment(ref DeferredLegacyAdaptersForTests);
                        }
                        else if (skipPixelValidation || validatedRgbAlias)
                        {
                            // 遅延グラフの画素値はまだ検証できていない。
                            // 後続の変換では通常エフェクト側の受け入れ条件を適用する。
                            if (validatedRgbAlias)
                            {
                                validatedOutput = validatedInput;
                                validatedGraph = graphProof;
                            }
                            else if (skipCstPixels)
                            {
                                Interlocked.Increment(ref SkippedCstPixelValidations);
                            }

                            if (createPointEffect is not null && following?.Program is { } followingProgram && CanExecutePointOperation(header))
                            {
                                try
                                {
                                    followingBuffers ??= new();
                                    storage.FollowingPending = followingBuffers.TryAcquire(device!, context!, immediate!, header, followingProgram, identity.Stamp.DeviceGeneration, NumericPolicy, InlineNumericRecovery && NumericPolicy == NumericPixelPolicy.StandardCompatible);
                                    if (storage.FollowingPending is not null)
                                    {
                                        validationBatch = new(immediate!);
                                        storage.FollowingPending.Submit(context!, immediate!, image, validationBatch);
                                    }
                                }
                                catch (Exception error) { following.Failure = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error); }
                                validationBatch?.Complete(tx.Cancellation);
                            }
                        }
                        else
                        {
                            if (storage.Capture is not null && !SameGeometry(storage.Capture.Geometry, geometry))
                            {
                                storage.Candidate!.Dispose();
                                storage.Candidate = null;
                                storage.Capture.Dispose();
                                storage.Capture = null;
                            }
                            if (rgb is not null && storage.Candidate is { } cached && (cached.PixelFormat != rgb.Format))
                            {
                                cached.Dispose();
                                storage.Candidate = null;
                            }
                            var rgbDrawing = !DisableFusedDrawingForTests && rgb is { PreferNativeInputDrawing: true, NumericStorage: ColorEncodingNumericStorage.Rgb32, IsAlias: false }
                                && NumericPolicy == NumericPixelPolicy.StandardCompatible && InlineNumericRecovery && encodingDirection == ColorEncodingDirection.Encode
                                && validatedInput is null && !transparentCanvas && validationBatch is null && ColorEncodingConversionProgram.CanDraw(canonicalProgram)
                                && geometry.DrawingBounds == geometry.RasterBounds && geometry.SemanticBounds == geometry.RasterBounds && geometry.LayoutBounds == geometry.RasterBounds
                                && (device!.CheckFormatSupport(Vortice.DXGI.Format.R32G32B32A32_Float) & FormatSupport.RenderTarget) != 0;
                            var useDrawing = rgbDrawing || supportsDrawing && !DisableFusedDrawingForTests && normalizeTransparentAlpha
                                && encodingDirection is not null && validatedInput is null && !transparentCanvas
                                && validationBatch is null && canonicalProgram.TableLayout is null && !canonicalProgram.HasStagedValidation
                                && geometry.DrawingBounds == geometry.RasterBounds;
                            if (storage.Candidate is { } drawingCandidate && drawingCandidate.IsDrawingTarget != useDrawing)
                            {
                                storage.Candidate.Dispose();
                                storage.Candidate = null;
                            }
                            if (storage.Capture is null)
                            {
                                storage.Capture = ColorEncodingInputCapture.Create(device!, context!, geometry, identity);
                                storage.Capture.BindContextsForReuse(context!, immediate!);
                                storage.Candidate = ColorEncodingCandidate.Create(device!, context!, geometry.StorageWidth, geometry.StorageHeight, drawingTarget: useDrawing, knownIdentity: identity, pixelFormat: rgb?.Format ?? PixelFormat.Rgba16Float);
                            }
                            storage.Candidate ??= ColorEncodingCandidate.Create(device!, context!, geometry.StorageWidth, geometry.StorageHeight, drawingTarget: useDrawing, knownIdentity: identity, pixelFormat: rgb?.Format ?? PixelFormat.Rgba16Float);
                            ConfigureExecutionForTests?.Invoke(storage.Capture, storage.Candidate!);
                            Check();
                            var inlineRecovery = InlineNumericRecovery && NumericPolicy == NumericPixelPolicy.StandardCompatible && !preserveSharedGraph
                                && (rgb is null || rgb.NumericStorage == ColorEncodingNumericStorage.Rgb32 && !sharedIdentity);
                            var resources = cache.Acquire(device!, identity.Stamp.DeviceGeneration, canonicalProgram, encodingDirection ?? ColorEncodingDirection.Decode, rgb?.IsAlias ?? encodingDirection is null, validationOnly: sharedIdentity && !transparentCanvas, normalizeTransparentAlpha: normalizeTransparentAlpha, drawingScan: useDrawing, numericPolicy: NumericPolicy, inlineRecovery: inlineRecovery, numericStorage: rgb?.NumericStorage ?? ColorEncodingNumericStorage.Legacy16);
                            if (validatedInput is not null && encodingDirection is not null)
                            {
                                validatedInput.ExecuteTo(storage.Candidate!, immediate!, resources, tx.Cancellation);
                                storage.Capture.PreparePositionOnly(context!, immediate!);
                            }
                            else if (useDrawing)
                            {
                                if (storage.Drawing is not null && storage.Drawing.ExecutionKey != resources.CacheKey)
                                {
                                    storage.Drawing.Dispose();
                                    storage.Drawing = null;
                                }
                                storage.Drawing ??= new(context!, canonicalProgram, encodingDirection!.Value, resources.CacheKey, resources.UsesDirectDrawing, rgb?.NumericStorage ?? ColorEncodingNumericStorage.Legacy16);
                                ConfigureDrawingForTests?.Invoke(storage.Drawing);
                                Check();
                                storage.Drawing.Effect.SetInput(0, image, true);
                                using var converted = storage.Drawing.Effect.Output;
                                storage.Candidate!.BindDrawingCapture(immediate!, storage.Capture, storage.Drawing);
                                storage.Capture.CaptureDrawingQueued(context!, immediate!, converted, storage.Candidate.DrawingTarget, storage.Candidate.DrawingReadView);
                                try
                                {
                                    Check();
                                    storage.Candidate.BindQueuedCapture(immediate!, storage.Capture);
                                    storage.Candidate.Execute(immediate!, resources, storage.Capture.InputViewForQueuedExecution(immediate!), tx.Cancellation);
                                    storage.Capture.CompleteQueuedCapture(immediate!, completedCandidate: storage.Candidate);
                                    Interlocked.Increment(ref FusedOrdinaryDrawings);
                                }
                                catch (Exception submissionFailure)
                                {
                                    try
                                    {
                                        storage.Capture.CompleteQueuedCapture(immediate!, submitPending: true, completedCandidate: storage.Candidate.ProducerCompleted ? storage.Candidate : null);
                                    }
                                    catch (Exception captureFailure) { throw new AggregateException(submissionFailure, captureFailure); }
                                    throw;
                                }
                            }
                            else
                            {
                                if (createPointEffect is not null && following?.Program is { } followingProgram && CanExecutePointOperation(header))
                                {
                                    try
                                    {
                                        followingBuffers ??= new();
                                        storage.FollowingPending = followingBuffers.TryAcquire(device!, context!, immediate!, header, followingProgram, identity.Stamp.DeviceGeneration, NumericPolicy, InlineNumericRecovery && NumericPolicy == NumericPixelPolicy.StandardCompatible);
                                        if (storage.FollowingPending is not null)
                                        {
                                            validationBatch ??= new(immediate!);
                                        }
                                    }
                                    catch (Exception error) { following.Failure = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error); }
                                }
                                if (validationBatch is not null)
                                {
                                    validationBatch.Submit(context!, validationImage ?? image, storage.Capture, storage.Candidate!, resources);
                                    ValidationBatchProbeForTests?.Invoke("tone-submitted");
                                    Check();
                                    if (storage.FollowingPending is not null)
                                    {
                                        try
                                        {
                                            storage.FollowingPending.Submit(context!, immediate!, image, validationBatch);
                                        }
                                        catch (Exception error) { following!.Failure = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error); }
                                    }
                                    ValidationBatchProbeForTests?.Invoke("before-complete");
                                    validationBatch.Complete(tx.Cancellation);
                                    ValidationBatchProbeForTests?.Invoke("after-complete");
                                    Check();
                                }
                                else
                                {
                                    if (transparentCanvas)
                                    {
                                        storage.Capture.CaptureTransparentCanvas(context!, immediate!, image, tx.Cancellation);
                                    }
                                    else
                                    {
                                        storage.Capture.CaptureQueued(context!, immediate!, validationImage ?? image);
                                    }

                                    try
                                    {
                                        Check();
                                        if (!transparentCanvas)
                                        {
                                            storage.Candidate!.BindQueuedCapture(immediate!, storage.Capture);
                                        }

                                        storage.Candidate!.Execute(immediate!, resources,
                                            transparentCanvas ? storage.Capture.InputView : storage.Capture.InputViewForQueuedExecution(immediate!), tx.Cancellation);
                                        if (!transparentCanvas)
                                        {
                                            storage.Capture.CompleteQueuedCapture(immediate!, completedCandidate: storage.Candidate);
                                        }
                                    }
                                    catch (Exception submissionFailure)
                                    {
                                        if (!transparentCanvas)
                                        {
                                            try
                                            {
                                                storage.Capture.CompleteQueuedCapture(immediate!, submitPending: true, completedCandidate: storage.Candidate!.ProducerCompleted ? storage.Candidate : null);
                                            }
                                            catch (Exception captureFailure) { throw new AggregateException(submissionFailure, captureFailure); }
                                        }

                                        throw;
                                    }
                                }
                            }
                            if (storage.Candidate!.RequiresNumericMaterialization)
                            {
                                // 厳密な一体検査が完了した。判定用のビットマップは内部で扱う。
                                // この例外時に限り、借用中の同じネイティブグラフをもう一度評価する。
                                storage.Candidate.ResetAfterRetirement();
                                storage.Capture.ResetAfterRetirement();
                                var recovery = cache.Acquire(device!, identity.Stamp.DeviceGeneration, canonicalProgram, encodingDirection!.Value,
                                    normalizeTransparentAlpha: true, numericPolicy: NumericPolicy);
                                storage.Capture.CaptureQueued(context!, immediate!, image);
                                try
                                {
                                    storage.Candidate.BindQueuedCapture(immediate!, storage.Capture);
                                    storage.Candidate.Execute(immediate!, recovery, storage.Capture.InputViewForQueuedExecution(immediate!), tx.Cancellation);
                                    storage.Capture.CompleteQueuedCapture(immediate!, completedCandidate: storage.Candidate);
                                }
                                catch (Exception failure)
                                {
                                    try
                                    {
                                        storage.Capture.CompleteQueuedCapture(immediate!, submitPending: true, completedCandidate: storage.Candidate.ProducerCompleted ? storage.Candidate : null);
                                    }
                                    catch (Exception cleanup) { throw new AggregateException(failure, cleanup); }
                                    throw;
                                }
                            }
                            Check();
                            if (preserveSharedGraph && (storage.Candidate.RequiresNumericMaterialization || storage.Candidate.RecoveredPixelFlags != 0))
                            {
                                // 検証専用の経路には正規化した出力がない。完了済みの FP32 キャプチャを再利用し、
                                // ネイティブ描画のカバレッジに例外があった場合だけ実体化する。
                                storage.Candidate.ResetAfterRetirement();
                                ConfigureExecutionForTests?.Invoke(storage.Capture, storage.Candidate);
                                Check();
                                // 最初の走査で復旧が必要と判定した。同じキャプチャを
                                // FP32 の恒等変換で実体化して修正する。診断フラグは再収集せず、
                                // GPU の完了を確認してから結果を使う。
                                var finiteRecovery = InlineNumericRecovery && NumericPolicy == NumericPixelPolicy.StandardCompatible
                                    && rgb is { NumericStorage: ColorEncodingNumericStorage.Rgb32, IsAlias: true, Materialize: false };
                                var materializer = cache.Acquire(device!, identity.Stamp.DeviceGeneration, canonicalProgram, ColorEncodingDirection.Decode, true,
                                    normalizeTransparentAlpha: rgb is null, numericPolicy: NumericPolicy, inlineRecovery: finiteRecovery, numericStorage: rgb?.NumericStorage ?? ColorEncodingNumericStorage.Legacy16);
                                storage.Candidate.Execute(immediate!, materializer, storage.Capture.InputView, tx.Cancellation);
                                preserveSharedGraph = false;
                            }
                            if (!preserveSharedGraph && !capturedRgbSnapshot)
                            {
                                storage.Capture.PositionOutput(context!, immediate!, storage.Candidate!.Image, tx.Cancellation);
                            }

                            if (!preserveSharedGraph && !capturedRgbSnapshot && (encodingDirection is not null || canonicalCopy || normalizeTransparentAlpha))
                            {
                                validatedOutput = DirectXValidatedSurface.TryCreate(storage.Capture, storage.Candidate!, storage.Capture.PositionedImage);
                            }
                            // 画素単位のエフェクトのパラメーターと入力を所有し、固定できるのはこの領域だけ。
                            // 任意のネイティブグラフの借用中に、その状態が変わらない保証はない。
                            if (preserveSharedGraph && (createPointEffect is not null || rgb is not null))
                            {
                                validatedGraph = DirectXValidatedGraph.TryCreate(storage.Candidate!, image, header, storage.Capture,
                                    input.HasReplayStableGraph(context!, image, unconditionalOnly: true) || graphProof?.ReplayStable == true,
                                    graphProof is not null ? () => graphProof.ReplayStable : null);
                                ValidationCaptureAcceptedForTests?.Invoke(storage.Capture!, storage.Candidate!);
                            }
                        }
                        Check();
                        // 元の FP32 遅延グラフを保持する。ビットマップに実体化すると、
                        // 後続の幾何変換でハードウェア補間の結果が変わる。
                        var borrowedGraph = rawSnapshotGraph ?? (preserveSharedGraph ? image : storage.Capture!.PositionedImage);
                        var acquired = encodingDirection is not null || canonicalCopy || createPointEffect is not null || normalizeTransparentAlpha ? borrowedGraph.QueryInterface<ID2D1Image>() : sharedIdentity ? borrowedGraph.QueryInterface<ID2D1Image>()
                            : createGraph(context!, borrowedGraph, request!) ?? throw new InvalidOperationException("SDK graph factory returned no output.");
                        if (ReferenceEquals(acquired, borrowedGraph))
                        {
                            throw new InvalidOperationException("Native graph acquisition must return an independent owned image.");
                        }

                        storage.Graph = acquired;
                        Check();
                        // 完了した RGB 画素は新しい不変テクスチャが所有する。
                        // 以前の処理器のグラフを保持すると、その RGB スロットが次の Update まで残る。
                        if (capturedRgbSnapshot)
                        {
                            independentMaterialization = storage.TryUseIndependentLayout(context!, header.LayoutBounds, queuedRgbSnapshot ? immediate : null);
                            if (!independentMaterialization)
                            {
                                throw new InvalidOperationException("rgb-snapshot-independent-layout-mismatch");
                            }
                        }
                        else if (rgb is not null && !preserveSharedGraph && storage.Candidate is { Accepted: true, ProducerCompleted: true, ValidationOnly: false } completed &&
                            completed.IsCompletedImageCurrent(completed.ValidationEpoch) && storage.Capture!.PositionedInputIdentity == completed.Image.NativePointer)
                        {
                            if (IndependentRgbOriginalLayoutProbeForTests is { } probe)
                            {
                                var nativeBounds = context!.GetImageLocalBounds(layout);
                                probe(header.LayoutBounds, new(nativeBounds.Left, nativeBounds.Top, nativeBounds.Right, nativeBounds.Bottom));
                            }
                            independentMaterialization = storage.TryUseIndependentLayout(context!, header.LayoutBounds);
                        }
                        storage.Layout ??= canonicalCopy ? storage.Graph.QueryInterface<ID2D1Image>() : layout.QueryInterface<ID2D1Image>();
                        Check();
                    }, () =>
                    {
                        // コマンドの発行前に受付を拒否した場合、この処理による未確認の GPU 作業はない。
                        // 確保した作業を片付け、借用終了後に利用側の完了を確認する。
                        // 片付けまたは完了確認に失敗した資源は隔離する。
                        validationBatch?.Complete(CancellationToken.None);
                        if (queuedRgbSnapshot && storage.Capture is { HasPendingRootSnapshot: true } pendingCapture)
                        {
                            pendingCapture.CompleteQueuedCapture(immediate!, submitPending: true);
                        }
                        storage.Dispose();
                        Prove(consumer!);
                        consumerProven = true;
                        consumerReturnAttempted = true;
                        consumer!.Dispose();
                        consumer = null;
                    });
                    // 所有する画素単位の検証と正準コピーの検証は、各経路の最後の GPU コマンドになる。
                    // 正準出力の位置指定は、受理済みビットマップを保持するか
                    // 配置を記録したコマンドリストを作る。評価するのは後段の利用側。
                    // 生成側の GPU 完了は検証コマンドで判定できる。
                    // 未知のグラフ、後続の符号化、ネイティブ完了を証明できない候補やキャプチャでは、
                    // 従来どおり末尾で完了を確認する。
                    if (capturedRgbSnapshot && !queuedRgbSnapshot)
                    {
                        if (consumer.Marker.TryCompleteCapturedSubmission(immediate!, storage.Capture!))
                        {
                            Interlocked.Increment(ref RawSnapshotCompletionReusesForTests);
                        }
                    }
                    else if (!skipPixelValidation && storage.FollowingPending is null
                        && storage.Candidate is not null && storage.Capture is not null
                        && (capturedRgbSnapshot || (preserveSharedGraph && createPointEffect is not null)
                            || (canonicalCopy && !DisableCanonicalCompletionReuseForTests && !preserveSharedGraph
                                && !storage.Candidate.ValidationOnly
                                && storage.Capture.PositionedInputIdentity == storage.Candidate.Image.NativePointer)))
                    {
                        consumer.Marker.TryCompleteAcceptedSubmission(immediate!, storage.Candidate, storage.Capture);
                    }

                    var releaseForPoll = pollIdentityInputOutsideD2DLock && tx.Frame.Domain == ExecutionDomain.Preview && preserveSharedGraph
                        && rgb is { IsAlias: true, Materialize: false, LegacyInputUpgrade: false, NumericStorage: ColorEncodingNumericStorage.Rgb32 }
                        && storage.PointEffect is null && storage.Capture is null && storage.FollowingPending is null;
                    if (!queuedRgbSnapshot)
                    {
                        Prove(consumer, releaseForPoll ? protection : null);
                        consumerProven = true;
                    }
                    Check();
                    if (independentMaterialization && !queuedRgbSnapshot)
                    {
                        if (storage.Capture!.RetainsSourceGraph)
                        {
                            storage.Capture.DetachCompletedSource();
                        }

                        storage.Candidate?.ClearRgbRetiredSource();
                        storage.Drawing?.ClearInput();
                    }
                    if (skipCstPixels && consumer.Marker.MarkerEnqueues > 0)
                    {
                        Interlocked.Increment(ref CstProducerQueriesForTests);
                    }
                    // このクエリは、対象キューのキャプチャと計算がすべて発行された後に置かれている。
                    // Create は完了済みの証明を同期的に確認する。証明自体は保持しない。
                    var producer = consumer.Marker;
                    var encode = encodingDirection == ColorEncodingDirection.Encode;
                    var outputEncoding = rgb is not null || preserveRepresentation ? header.PixelEncoding : encode ? ColorEncoding.FromProgram(canonicalProgram.Plan) : ColorEncoding.Canonical;
                    if (skipCstPixels && preserveSharedGraph && !normalizeTransparentAlpha && cstOwnedGraph is null)
                    {
                        cstOwnedGraph = new(storage.Graph!, header, () => !storage.Ended);
                    }

                    var outputDescription = rgb is not null || encodingDirection is null ? header.Encoding : encode ? encodedDescription! :
                        new PixelEncoding(ColorPrimaries.Bt2020, ColorTransfer.Linear, ColorMatrix.IdentityRgb, ColorRange.FloatUnbounded, 100,
                            canonicalProgram.ReinterpretEncoder is not null ? encodedDescription!.NominalPeak : header.Encoding.NominalPeak, 100, AlphaMode.Premultiplied, true, true, true);
                    PublicationProbeForTests?.Invoke("before-create");
                    ColorFrameInfo MakeInfo(ResourceStamp resource) => rgb is not null ? rgb.Info(resource, tx.Effect, preserveSharedGraph ? header.DrawingBounds : storage.Capture!.OutputGeometry.DrawingBounds,
                            preserveSharedGraph ? header.RasterBounds : storage.Capture!.OutputGeometry.RasterBounds, preserveSharedGraph ? header.Storage : new(storage.Capture!.Width, storage.Capture.Height)) :
                        new(header.Frame, header.Binding, header.Context, resource, preserveRepresentation ? header.Stage : encode ? FrameStage.OutputEncodedRgb : FrameStage.CanonicalWorking, outputDescription, header.PixelFormat,
                            ImageTransport.DeferredGraph, DrawPrecision.Float16, null, true, false, false, header.SemanticBounds,
                            preserveSharedGraph ? header.DrawingBounds : storage.Capture!.OutputGeometry.DrawingBounds, header.LayoutBounds,
                            preserveSharedGraph ? header.RasterBounds : storage.Capture!.OutputGeometry.RasterBounds,
                            preserveSharedGraph ? header.Storage : new(storage.Capture!.Width, storage.Capture.Height), encodingDirection is not null ? encode ? "native-encoding-encode" : "native-encoding-decode" : sharedIdentity ? preserveSharedGraph ? "native-shared-canonical-identity" : "native-canonical-alpha-normalized" : canonicalCopy ? "native-canonical-subgraph-copy" : request!.ToneMapping == TransformMapping.None && request.GamutMapping == TransformMapping.None
                                ? "native-canonical-identity" : "native-canonical-analytic", header.Metadata, tx.Effect, outputEncoding);
                    if (queuedRgbSnapshot)
                    {
                        candidateOutput = DirectXTransformOutputLease.CreateQueuedRoot(identity, context!, storage.Graph!, storage.Layout!,
                            MakeInfo, uses, [retained!], storage, storage.CompleteQueuedRoot);
                        retained = null;
                        storage.RootCaptureConsumer = consumer;
                        storage.RootCaptureBarrier = barrier;
                        consumer = null;
                        barrier = null;
                    }
                    else
                    {
                        candidateOutput = DirectXTransformOutputLease.Create(identity, context!, storage.Graph!, storage.Layout!, MakeInfo, uses, producer,
                            independentMaterialization ? Array.Empty<IColorFrame>() : [retained!], storage, validatedOutput, validatedGraph, cstOwnedGraph, replayStableGraph: capturedRgbSnapshot);
                        if (!independentMaterialization)
                        {
                            retained = null;
                        }
                    }

                    lock (gate)
                    {
                        output = candidateOutput;
                    }

                    if (storage.FollowingPending is not null)
                    {
                        storage.FollowingPending.BindSource(candidateOutput);
                        following!.Pending = storage.FollowingPending;
                        storage.FollowingPending = null;
                    }
                    PublicationProbeForTests?.Invoke("after-create");
                    if (!queuedRgbSnapshot)
                    {
                        consumerReturnAttempted = true;
                        consumer!.Dispose();
                        PublicationProbeForTests?.Invoke("consumer-returned");
                        consumer = null;
                        barrier!.Dispose();
                        barrier = null;
                        PublicationProbeForTests?.Invoke("barrier-returned");
                    }
                    if (independentMaterialization && !queuedRgbSnapshot)
                    {
                        ReleaseIndependentInput();
                        Interlocked.Increment(ref IndependentRgbMaterializationsForTests);
                    }
                    Check();
                    storage.Reusable = true;
                    return candidateOutput;
                }
                finally { protection.Leave(); }
            }
            catch (Exception failure)
            {
                var errors = new List<Exception> { failure };
                if (prepared is not null)
                {
                    var unused = prepared;
                    prepared = null;
                    try
                    {
                        unused.Dispose();
                    }
                    catch (Exception cleanup) { errors.Add(cleanup); }
                }
                try
                {
                    validationBatch?.Complete(CancellationToken.None);
                }
                catch (Exception cleanup) { errors.Add(cleanup); }
                if (candidateOutput is not null)
                {
                    if (consumer is not null)
                    {
                        var pending = consumer;
                        try
                        {
                            if (!consumerReturnAttempted)
                            {
                                consumerReturnAttempted = true;
                                pending.Dispose();
                            }
                        }
                        catch (Exception cleanup)
                        {
                            errors.Add(cleanup);
                            lock (gate)
                            {
                                closed = true;
                            }

                            lock (retentionGate)
                            {
                                failed.Add(pending);
                            }
                        }
                        // 失敗した Dispose を再実行しても何もしない場合がある。最初のタスク結果を保持する。
                        if (!pending.CpuClosure.IsCompletedSuccessfully || !pending.HandoffCompletion.IsCompletedSuccessfully)
                        {
                            failedInputCleanup = Task.WhenAll(pending.CpuClosure, pending.HandoffCompletion);
                            if (pending.CpuClosure.IsFaulted || pending.CpuClosure.IsCanceled || pending.HandoffCompletion.IsFaulted || pending.HandoffCompletion.IsCanceled)
                            {
                                lock (gate)
                                {
                                    closed = true;
                                }

                                lock (retentionGate)
                                {
                                    failed.Add(pending);
                                }
                            }
                        }
                        consumer = null;
                    }
                    try
                    {
                        barrier?.Dispose();
                        barrier = null;
                    }
                    catch (Exception cleanup)
                    {
                        errors.Add(cleanup);
                        lock (gate)
                        {
                            closed = true;
                        }

                        lock (retentionGate)
                        {
                            failed.Add(barrier!);
                        }
                    }
                    try
                    {
                        candidateOutput.Dispose();
                    }
                    catch (Exception cleanup) { errors.Add(cleanup); }
                    if (retained is not null)
                    {
                        try
                        {
                            ReleaseIndependentInput();
                        }
                        catch (Exception cleanup) { errors.Add(cleanup); }
                    }
                }
                else
                {
                    bool storageSafe = true, nativeSafe = true;
                    try
                    {
                        if (queuedRgbSnapshot && storage.Capture is { HasPendingRootSnapshot: true } pendingCapture)
                        {
                            pendingCapture.CompleteQueuedCapture(immediate!, submitPending: true);
                        }
                        storage.Dispose();
                    }
                    catch (Exception cleanup) { storageSafe = false; errors.Add(cleanup); }
                    if (!storageSafe)
                    {
                        try
                        {
                            storage.Isolate();
                        }
                        catch (Exception cleanup) { nativeSafe = false; errors.Add(cleanup); }
                    }

                    try
                    {
                        marker?.Dispose();
                    }
                    catch (Exception cleanup) { errors.Add(cleanup); }
                    // 完了済みの証明と、返却に失敗した結果の両方を保持する。
                    // 完了マーカーを再発行せず、破棄済みの入力から Info を取得しない。
                    if (consumer is not null && storageSafe && !consumerReturnAttempted)
                    {
                        try
                        {
                            if (!consumerProven)
                            {
                                Prove(consumer);
                                consumerProven = true;
                            }
                            consumerReturnAttempted = true;
                            consumer.Dispose();
                            consumer = null;
                        }
                        catch (Exception cleanup) { errors.Add(cleanup); }
                    }

                    if (consumer is not null)
                    {
                        lock (gate)
                        {
                            closed = true;
                        }

                        try
                        {
                            consumer.RequestHandoff();
                        }
                        catch (Exception cleanup) { errors.Add(cleanup); nativeSafe = false; }
                        if (nativeSafe)
                        {
                            try
                            {
                                barrier?.Dispose();
                                barrier = null;
                            }
                            catch (Exception cleanup) { errors.Add(cleanup); nativeSafe = false; }
                        }

                        var hold = new FailedInput(retained, consumer, barrier, storage);
                        retained = null;
                        barrier = null;
                        failedInputCleanup = hold.Completion.Task;
                        lock (retentionGate)
                        {
                            failed.Add(hold);
                        }

                        if (nativeSafe)
                        {
                            _ = ReleaseFailedInputAsync(hold);
                        }
                        else
                        {
                            hold.Completion.TrySetException(new AggregateException("Native storage did not commit; upstream ownership retained.", errors));
                        }

                        if (nativeSafe)
                        {
                            _ = CommitNativeAsync(consumer.CpuClosure);
                        }
                        else
                        {
                            nativeCommit.TrySetException(new AggregateException("Native closure failed.", errors));
                        }
                    }
                    if (nativeSafe)
                    {
                        try
                        {
                            barrier?.Dispose();
                            barrier = null;
                        }
                        catch (Exception cleanup) { errors.Add(cleanup); nativeSafe = false; }
                    }

                    if (nativeSafe)
                    {
                        try
                        {
                            retained?.Dispose();
                        }
                        catch (Exception cleanup) { errors.Add(cleanup); }
                    }
                    else if (retained is not null || barrier is not null)
                    {
                        lock (retentionGate)
                        {
                            failed.Add(new object?[] { retained, barrier, storage });
                        }
                    }

                    if (consumer is null)
                    {
                        if (nativeSafe)
                        {
                            nativeCommit.TrySetResult();
                        }
                        else
                        {
                            nativeCommit.TrySetException(new AggregateException("Native closure failed.", errors));
                        }
                    }
                }
                if (errors.Count == 1)
                {
                    throw;
                }

                if (failure is OperationCanceledException cancelled && cancelled.CancellationToken == tx.Cancellation)
                {
                    throw new OperationCanceledException("Native encoding cancelled; cleanup failed.", new AggregateException(errors), tx.Cancellation);
                }

                throw new AggregateException("Native encoding and cleanup failed.", errors);
            }
            finally
            {
                lock (gate)
                {
                    executing = false;
                }
            }
            void ReleaseIndependentInput()
            {
                var previous = retained;
                retained = null;
                if (previous is null)
                {
                    return;
                }

                try
                {
                    previous.Dispose();
                }
                catch (Exception error)
                {
                    lock (gate)
                    {
                        closed = true;
                        failedInputCleanup = Task.FromException(error);
                    }
                    lock (retentionGate)
                    {
                        failed.Add(previous);
                    }

                    throw;
                }
            }
            void Check()
            {
                tx.Cancellation.ThrowIfCancellationRequested();
                var current = tx.IsCurrent && authority.IsCurrent && context is not null && identity.IsCurrent(context);
                tx.Cancellation.ThrowIfCancellationRequested();
                if (!current)
                {
                    throw new InvalidOperationException("Native encoding transaction or context closed.");
                }
            }
        }
        internal static bool CanExecutePointOperation(ColorFrameInfo h)
            => h.PixelEncoding.IsCanonical && h.Stage == FrameStage.CanonicalWorking && h.Precision == DrawPrecision.Float16
                && h.SemanticBounds == h.RasterBounds && h.DrawingBounds == h.RasterBounds
                && h.RasterBounds.Left == MathF.Floor(h.RasterBounds.Left) && h.RasterBounds.Top == MathF.Floor(h.RasterBounds.Top)
                && h.RasterBounds.Right - h.RasterBounds.Left == h.Storage.Width
                && h.RasterBounds.Bottom - h.RasterBounds.Top == h.Storage.Height;
        private static bool IsCanonicalRequest(PreparedTransformRequest request, bool allowsMapping) => request.Operation == ColorTransformOperation.EffectTransform
            && request.ExecutionDomain is ExecutionDomain.EffectPreview or ExecutionDomain.EffectExport && request.Direction == ColorTransformDirection.Forward
            && request.CanonicalContractVersion == "canonical-linear-bt2020-v1" && request.Selection is null
            && request.Source == request.Destination && request.Source is { Curve: TransformTransferCurve.Linear, LinearScaleTo100Nits: 1 }
            && request.Source.Description is
            {
                GamutId: "bt2020-d65", WhitePointId: "d65", TransferId: "linear", ReferenceWhiteNits: 100,
                MatrixId: "identity-rgb", RangeId: "float-unbounded", ReferenceKind: "scene", UnitNits: 100
            }
            && double.IsFinite(request.Source.Description.Gamma) && request.Source.Description.Gamma > 0
            && double.IsFinite(request.Source.Description.NominalPeakNits) && request.Source.Description.NominalPeakNits > 0
            && double.IsFinite(request.Source.HlgSystemGamma) && request.Source.HlgSystemGamma > 0
            && request.Source.Primaries == new TransformPrimaries(new(.708, .292), new(.170, .797), new(.131, .046), new(.3127, .3290))
            && double.IsFinite(request.MappingPeakScaleTo100Nits) && request.MappingPeakScaleTo100Nits > 0
            && request.NumericDomain is { AllowsNegative: true, AllowsOverRange: true, RejectsNonFinite: true }
            && request.Alpha is { IsPremultiplied: true, RejectsInvalidPremultiplication: true }
            && Enum.IsDefined(request.ToneMapping) && Enum.IsDefined(request.GamutMapping)
            && (allowsMapping || request.ToneMapping == TransformMapping.None && request.GamutMapping == TransformMapping.None)
            && (!allowsMapping || AnalyticTransformPreparation.TryCreate(request, out _, out _));
        private static bool IsCanonicalProgram(GpuEncodingProgram program)
        {
            var expected = canonical.Value;
            return program.Plan.MatchesPreparation(expected.Plan)
                && program.HasInverse == expected.HasInverse && program.TableLayout is null
                && program.MatchesSource(expected) && program.Plan.ScaleTo100Nits == 1;
        }
        private static bool SameGeometry(FrameRasterGeometry a, FrameRasterGeometry b) =>
            a.SemanticBounds == b.SemanticBounds && a.DrawingBounds == b.DrawingBounds && a.LayoutBounds == b.LayoutBounds
            && a.RasterBounds == b.RasterBounds && a.StorageWidth == b.StorageWidth && a.StorageHeight == b.StorageHeight;
        private static void Prove(DirectXNativeConsumerHold consumer, ID2D1Multithread? releaseDuringPoll = null)
        {
            if (consumer.Enqueue(consumer.Info.Context) != CompositeFrameStatus.Success)
            {
                throw new InvalidOperationException("Native input marker rejected.");
            }
            // エイリアスが、ポーリング中のグラフ参照と読み取りの排他を所有する。
            // マーカーは同じスレッドで保護中の D3D11 キューを照会する。
            releaseDuringPoll?.Leave();
            try
            {
                Poll(() => consumer.Poll(consumer.Info.Context));
            }
            finally { releaseDuringPoll?.Enter(); }
        }
        private static void Prove(DirectXCompletionMarker marker)
        {
            if (marker.Enqueue(marker.Stamp) != CompositeFrameStatus.Success)
            {
                throw new InvalidOperationException("Producer marker rejected.");
            }

            Poll(() => marker.Poll(marker.Stamp));
        }
        private static void Poll(Func<CompositeFrameStatus> query)
        {
            var timer = Stopwatch.StartNew();
            CompositeFrameStatus status;
            while ((status = query()) == CompositeFrameStatus.Busy)
            {
                if (timer.Elapsed > TimeSpan.FromSeconds(10))
                {
                    throw new TimeoutException("Native producer completion unknown.");
                }

                Thread.Yield();
            }
            if (status != CompositeFrameStatus.Success)
            {
                throw new InvalidOperationException("Native producer proof unavailable: " + status);
            }
        }
        private sealed record FailedInput(IColorFrame? Input, DirectXNativeConsumerHold Consumer, IDisposable? Barrier, Storage Storage)
        {
            internal readonly TaskCompletionSource Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        private static async Task ReleaseFailedInputAsync(FailedInput hold)
        {
            try
            {
                await hold.Consumer.CpuClosure.ConfigureAwait(false);
                await hold.Consumer.HandoffCompletion.ConfigureAwait(false);
                hold.Input?.Dispose();
                hold.Completion.TrySetResult();
                lock (retentionGate)
                {
                    failed.Remove(hold);
                }
            }
            catch (Exception failure) { hold.Completion.TrySetException(failure); }
        }
        private async Task CommitNativeAsync(Task nativeCpuClosure)
        {
            try
            {
                await nativeCpuClosure.ConfigureAwait(false);
                nativeCommit.TrySetResult();
            }
            catch (Exception failure) { nativeCommit.TrySetException(failure); }
        }
        private sealed class Storage(DirectXColorEncodingFrameFactory factory) : IDirectXFrameNativeStorage, IDirectXFrameMemoryAccounting
        {
            internal DirectXStaticEffectOutputCache.Budget.Claim? RgbClaim;
            private bool nativeReturnFailed;
            public void NativeReturnFailed()
            {
                nativeReturnFailed = true;
                RgbClaim?.Fail(new InvalidOperationException("rgb-storage-native-return-failed"));
            }
            private bool CanRetainRgb()
            {
                if (factory.RgbStorageBudget is not { } budget)
                {
                    return true;
                }

                if (nativeReturnFailed)
                {
                    return false;
                }

                Capture?.ClearRgbRetiredReferences();
                InputCapture?.ClearRgbRetiredReferences();
                Candidate?.ClearRgbRetiredSource();
                InputCandidate?.ClearRgbRetiredSource();
                var bytes = (Capture?.RgbRetainedBytes ?? 0) + (InputCapture?.RgbRetainedBytes ?? 0) + (Candidate?.RgbRetainedBytes ?? 0) + (InputCandidate?.RgbRetainedBytes ?? 0);
                return RgbClaim is { } claim ? claim.TryResize(bytes) : budget.TryAcquireBytes(bytes, out RgbClaim, factory.identity.MemoryBudget);
            }
            internal ColorEncodingInputCapture? Capture;
            internal ColorEncodingCandidate? Candidate;
            internal ColorEncodingInputCapture? InputCapture;
            internal ColorEncodingCandidate? InputCandidate;
            internal ID2D1Image? Graph, Layout;
            internal ID2D1Effect? PointEffect, ValidationEffect;
            internal ColorEncodingDrawing? Drawing;
            internal string? PointOperationKey;
            internal ID2D1Image? PointGraph, ValidationGraph;
            internal DirectXFollowingEncodingBuffers.Claim? FollowingPending, FollowingOwned;
            internal bool Reusable;
            internal DirectXNativeConsumerHold? RootCaptureConsumer;
            internal DirectXFrameRetirement.Barrier? RootCaptureBarrier;
            internal void CompleteQueuedRoot()
            {
                if (RootCaptureConsumer is not { } consumer)
                {
                    return;
                }
                if (factory.thread != Environment.CurrentManagedThreadId)
                {
                    throw new InvalidOperationException("Queued root completion belongs to its submitting thread.");
                }
                var capture = Capture!;
                var queue = factory.immediate!;
                capture.CompleteQueuedRootCapture(queue);
                if (consumer.Marker.TryCompleteCapturedSubmission(queue, capture))
                {
                    Interlocked.Increment(ref RawSnapshotCompletionReusesForTests);
                }
                Prove(consumer);
                capture.DetachCompletedSource();
                consumer.Dispose();
                RootCaptureBarrier!.Dispose();
                RootCaptureConsumer = null;
                RootCaptureBarrier = null;
            }
            private bool ended;
            internal bool Ended => ended;
            internal bool TryUseIndependentLayout(ID2D1DeviceContext context, FrameBounds bounds, ID3D11DeviceContext1? queuedRoot = null)
            {
                static FrameBounds Bounds(Vortice.RawRectF value) => new(value.Left, value.Top, value.Right, value.Bottom);
                if (Bounds(context.GetImageLocalBounds(Graph!)) == bounds)
                {
                    Layout = Graph!.QueryInterface<ID2D1Image>();
                    return true;
                }
                // DrawImage はソース矩形の小数座標を記録する。Crop の画素格子への丸めは生じない。
                // 完了済みの独立したビットマップに、配置だけを重ねる。
                var command = context.CreateCommandList();
                Layout = command;
                if (queuedRoot is null)
                {
                    Capture!.RecordIndependentLayout(context, command, Graph!, bounds);
                }
                else
                {
                    Capture!.RecordQueuedRootLayout(context, queuedRoot, command, Graph!, bounds);
                }
                var actual = Bounds(context.GetImageLocalBounds(Layout));
                IndependentRgbLayoutProbeForTests?.Invoke(bounds, actual);
                if (actual == bounds)
                {
                    return true;
                }

                Layout.Dispose();
                Layout = null;
                return false;
            }
            public void Dispose()
            {
                try
                {
                    DisposeCore();
                }
                catch (Exception error) { RgbClaim?.Fail(error); throw; }
            }
            private void DisposeCore()
            {
                if (ended)
                {
                    return;
                }

                CompleteQueuedRoot();
                var failures = new List<Exception>();
                if (PointEffect is not null || Drawing is not null)
                {
                    // 片付け時に、生成側の処理が完了したか分からない場合がある。
                    // 二つのネイティブ生成側の完了を確認してからエフェクトの入力を変更する。
                    var protection = factory.multithread!;
                    protection.Enter();
                    try
                    {
                        FollowingPending?.RequireRetired();
                        Capture?.RequireRetired();
                        Candidate?.RequireRetired();
                        InputCapture?.RequireRetired();
                        InputCandidate?.RequireRetired();
                        PointEffect?.SetInput(0, null!, true);
                        ValidationEffect?.SetInput(0, null!, true);
                        Drawing?.ClearInput();
                    }
                    finally { protection.Leave(); }
                }
                foreach (var resource in new IDisposable?[] { Graph, Layout, PointGraph, ValidationGraph })
                {
                    try
                    {
                        resource?.Dispose();
                    }
                    catch (Exception failure) { failures.Add(failure); }
                }

                if (FollowingOwned is not null)
                {
                    FollowingOwned.Dispose();
                    FollowingOwned = null;
                    Capture = null;
                    Candidate = null;
                }
                FollowingPending?.Dispose();
                FollowingPending = null;
                if (Reusable && !nativeReturnFailed && failures.Count == 0 && ((Capture is not null && Candidate is not null) || PointEffect is not null || Drawing is not null))
                {
                    var protection = factory.multithread!;
                    protection.Enter();
                    try
                    {
                        Capture?.ResetAfterRetirement();
                        Candidate?.ResetAfterRetirement();
                        InputCapture?.ResetAfterRetirement();
                        InputCandidate?.ResetAfterRetirement();
                    }
                    finally { protection.Leave(); }
                    lock (factory.gate)
                    {
                        if (!factory.closed && factory.idleCapture is null && factory.idlePointEffect is null && factory.idleDrawing is null
                            && Capture is null && Candidate is null && InputCapture is null && InputCandidate is null
                            && CanRetainRgb())
                        {
                            factory.idleRgbClaim = RgbClaim;
                            RgbClaim = null;
                            factory.idleCapture = Capture;
                            factory.idleCandidate = Candidate;
                            factory.idleInputCapture = InputCapture;
                            factory.idleInputCandidate = InputCandidate;
                            factory.idlePointEffect = PointEffect;
                            factory.idleValidationEffect = ValidationEffect;
                            ValidationEffect = null;
                            factory.idleDrawing = Drawing;
                            Drawing = null;
                            factory.idlePointOperationKey = PointOperationKey;
                            Capture = null;
                            Candidate = null;
                            PointEffect = null;
                            InputCapture = null;
                            InputCandidate = null;
                        }
                    }
                }
                foreach (var resource in new IDisposable?[] { Drawing, PointEffect, ValidationEffect, Candidate, Capture, InputCandidate, InputCapture })
                {
                    try
                    {
                        resource?.Dispose();
                    }
                    catch (Exception failure) { failures.Add(failure); }
                }

                if (failures.Count != 0)
                {
                    RgbClaim?.Fail(new AggregateException(failures));
                    lock (retentionGate)
                    {
                        failed.Add(this);
                    }

                    throw new AggregateException("Native frame storage cleanup failed.", failures);
                }
                if (!nativeReturnFailed)
                {
                    RgbClaim?.Complete();
                    RgbClaim = null;
                }
                Graph = null;
                Layout = null;
                PointGraph = null;
                PointEffect = null;
                ValidationGraph = null;
                ValidationEffect = null;
                Candidate = null;
                Capture = null;
                InputCandidate = null;
                InputCapture = null;
                ended = true;
            }
            public void Isolate()
            {
                if (ended)
                {
                    return;
                }

                RgbClaim?.Fail(new InvalidOperationException("rgb-storage-completion-unknown"));
                lock (factory.gate)
                {
                    factory.closed = true;
                }

                var resources = new ComObject?[] { Graph, Layout, PointGraph, PointEffect, ValidationGraph, ValidationEffect }.Where(value => value is { NativePointer: not 0 }).Cast<ComObject>()
                    .Concat(Drawing?.GetNativeForIsolation() ?? []).Concat(Candidate?.GetNativeForIsolation() ?? []).Concat(Capture?.GetNativeForIsolation() ?? [])
                    .Concat(InputCandidate?.GetNativeForIsolation() ?? []).Concat(InputCapture?.GetNativeForIsolation() ?? [])
                    .Concat(FollowingPending?.NativeReferences() ?? [])
                    .Concat(factory.cache.GetNativeForIsolation()).Concat(factory.NativeReferences()).ToArray();
                NativeResourceIsolation.Retain(resources);
                if (FollowingOwned is not null)
                {
                    FollowingOwned.Isolate();
                    FollowingOwned = null;
                    Capture = null;
                    Candidate = null;
                }
                FollowingPending?.Isolate();
                FollowingPending = null;
                RootCaptureConsumer?.RequestHandoff();
                RootCaptureBarrier?.Dispose();
                RootCaptureConsumer = null;
                RootCaptureBarrier = null;
                Drawing = null;
                Candidate?.DetachAfterIsolation();
                Capture?.DetachAfterIsolation();
                InputCandidate?.DetachAfterIsolation();
                InputCapture?.DetachAfterIsolation();
                factory.cache.DetachAfterIsolation();
                factory.DetachContext();
                Graph = null;
                Layout = null;
                PointGraph = null;
                PointEffect = null;
                ValidationGraph = null;
                ValidationEffect = null;
                Candidate = null;
                Capture = null;
                InputCandidate = null;
                InputCapture = null;
                ended = true;
                lock (retentionGate)
                {
                    failed.Remove(this);
                }
            }
        }
        private ComObject[] NativeReferences() => new ComObject?[] { context, device, immediate, multithread }.Where(value => value is { NativePointer: not 0 }).Cast<ComObject>().ToArray();
        private void DetachContext()
        {
            context = null;
            device = null;
            immediate = null;
            multithread = null;
            isolated = true;
        }
        private void ReleaseContext()
        {
            var errors = new List<Exception>();
            try
            {
                BeforeReleaseContextForTests?.Invoke();
            }
            catch (Exception failure) { errors.Add(failure); }
            try
            {
                cache.Dispose();
            }
            catch (Exception failure) { errors.Add(failure); }
            foreach (var resource in new IDisposable?[] { followingBuffers, idleDrawing, idlePointEffect, idleValidationEffect, idleCandidate, idleCapture, idleInputCandidate, idleInputCapture })
            {
                try
                {
                    resource?.Dispose();
                }
                catch (Exception failure) { errors.Add(failure); }
            }

            foreach (var resource in NativeReferences())
            {
                try
                {
                    resource.Dispose();
                }
                catch (Exception failure) { errors.Add(failure); }
            }

            if (errors.Count != 0)
            {
                var error = new AggregateException("Native factory context cleanup failed.", errors);
                idleRgbClaim?.Fail(error);
                throw error;
            }
            idleRgbClaim?.Complete();
            idleRgbClaim = null;
            idleCandidate = null;
            idleCapture = null;
            idleDrawing = null;
            idlePointEffect = null;
            idleValidationEffect = null;
            idleInputCandidate = null;
            idleInputCapture = null;
            DetachContext();
        }
        public void Dispose() => Close(requestHandoff: true);
        // 通常のエフェクト終了では GPU 完了の証明を保持し、後段の借用が返るまで待つ。
        internal void Drain() => Close(requestHandoff: false);
        private void Close(bool requestHandoff)
        {
            lock (gate)
            {
                if (executing)
                {
                    throw new InvalidOperationException("Native factory is executing.");
                }

                if (closureStarted)
                {
                    return;
                }

                closed = true;
                closureStarted = true;
            }
            if ((output is not null && !output.CleanupCompletion.IsCompletedSuccessfully) || (failedInputCleanup is not null && !failedInputCleanup.IsCompletedSuccessfully))
            {
                lock (retentionGate)
                {
                    failed.Add(this);
                }

                try
                {
                    if (requestHandoff)
                    {
                        output?.RequestHandoff();
                    }
                }
                catch (Exception failure) { completion.TrySetException(failure); throw; }
                _ = CloseAsync();
                return;
            }
            try
            {
                if (!isolated)
                {
                    ReleaseContext();
                }

                completion.TrySetResult();
            }
            catch (Exception failure) { lock (retentionGate) { failed.Add(this); } completion.TrySetException(failure); throw; }
        }
        private async Task CloseAsync()
        {
            try
            {
                if (output is not null)
                {
                    await output.CleanupCompletion.ConfigureAwait(false);
                }

                if (failedInputCleanup is not null)
                {
                    await failedInputCleanup.ConfigureAwait(false);
                }

                if (!isolated)
                {
                    ReleaseContext();
                }

                completion.TrySetResult();
                lock (retentionGate)
                {
                    failed.Remove(this);
                }
            }
            catch (Exception failure) { completion.TrySetException(failure); }
        }
    }
}
