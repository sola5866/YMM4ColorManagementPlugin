using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.FileSource;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.ColorModel.Catalog;
using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.ColorModel.Presets;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Completion;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Direct3D11;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership;
using YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.Rendering.DirectX.Transforms.Encoding;
using YMM4ColorManagementPlugin.Rendering.DirectX.Transforms.PointChains;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Transforms.Effects
{
    /// <summary>機能が所有し、個数を制限した GPU 処理段です。実際の入力からネイティブの発行元と
    /// Pipeline の利用権生成器を取得します。借用した Update の権限は、セッションを保持しても延長されません。</summary>
    internal sealed class DirectXEffectSession : IDisposable
    {
        private static readonly object failedGate = new();
        private static readonly HashSet<IDisposable> failed = [];
        private static readonly GpuEncodingProgram canonical = CreateCanonical();
        private readonly DirectXFrameIdentityOwner identity;
        private readonly IFrameUseFactory uses;
        private readonly ID2D1DeviceContext context;
        private readonly HostObjectId root, source;
        private readonly long processor;
        private readonly ExecutionDomain domain;
        private readonly int thread = Environment.CurrentManagedThreadId;
        private readonly Dictionary<Stage, DirectXColorEncodingSession> stages = [];
        private DirectXPointChainSession? pointChain;
        private DirectXRgbPointChainSession? rgbPointChain;
        private Task completion = Task.CompletedTask;
        private bool closed;
        private enum Stage
        {
            Identity, Encode, Decode, Mapping, Reinterpret, InitialMapping, Representation, Conversion, EncodedReinterpret, Rgb, RgbDecode, RgbEncode
        }
        private ResolvedRgbEncodingPlan? conversionBefore, conversionAfter;
        private GpuEncodingProgram? conversionProgram;
        private ResolvedRgbEncodingPlan? encodedBefore, encodedAfter;
        private GpuEncodingProgram? encodedProgram;
        private ResolvedRgbEncodingPlan? preparedBefore, preparedAfter;
        private GpuEncodingProgram? preparedReinterpret;
        private readonly ColorEncodingPlanCache rgbPlans = new();
        internal GpuEncodingProgramCache RgbPrograms { get; } = new();
        private readonly DirectXStaticEffectOutputCache.Budget ownRgbStorageBudget = new(int.MaxValue, long.MaxValue);
        internal DirectXStaticEffectOutputCache.Budget? RgbStorageBudget
        {
            get; init;
        }
        public Task Completion => completion;
        private readonly bool cstDiagnosticPixelsOnly;
        internal static long RgbDispatchesForTests, RgbIdentityValidationsForTests, RgbLegacyExitsForTests;
        internal NumericPixelPolicy NumericPolicy { get; init; } = NumericPixelPolicy.StandardCompatible;
        internal NumericPixelPolicy RgbNumericPolicy => NumericPolicy;
        internal IGpuResourceMemoryBudget? RgbRetentionCapacity => identity.MemoryBudget;
        public DirectXEffectSession(IManagedEffectTransaction transaction) : this(transaction, false) { }
        internal DirectXEffectSession(IManagedEffectTransaction transaction, bool cstDiagnosticPixelsOnly)
        {
            this.cstDiagnosticPixelsOnly = cstDiagnosticPixelsOnly;
            ArgumentNullException.ThrowIfNull(transaction);
            if (transaction is not IFrameUpdateReadAuthority || transaction.Input is not DirectXFrameInputLease input)
            {
                throw new NotSupportedException("Effect session requires an issued native Update transaction.");
            }

            using var actual = input.RetainIssuedContext();
            (identity, uses) = input.RequireEnvironment(actual);
            context = identity.RetainContext(actual);
            root = transaction.Frame.Root;
            source = transaction.Frame.Source;
            processor = transaction.Effect.ProcessorId;
            domain = transaction.Frame.Domain;
            try
            {
                Require(transaction);
            }
            catch { context.Dispose(); throw; }
        }
        public bool Matches(IManagedEffectTransaction transaction)
            => !closed && thread == Environment.CurrentManagedThreadId && transaction.IsCurrent
                && transaction.Frame.Root == root && transaction.Frame.Source == source && transaction.Frame.Domain == domain
                && transaction.Effect.ProcessorId == processor && transaction.Context == identity.Stamp && identity.IsCurrent(context);
        internal DirectXPointChainSession.Claim? TryPreparePointChain(IManagedEffectTransaction transaction, IColorFrame input,
            IReadOnlyList<DirectXPointChainPlan> plans, Action requireMembership)
        {
            Require(transaction);
            if (cstDiagnosticPixelsOnly)
            {
                return null;
            }

            var output = RequireOutput(input);
            var h = output.Info;
            DirectXPointChainRequest.ProbeForTests?.Invoke($"geometry point={CanExecutePointOperation(h)} semantic={h.SemanticBounds} drawing={h.DrawingBounds} layout={h.LayoutBounds} raster={h.RasterBounds} storage={h.Storage}");
            if (!CanExecutePointOperation(h) || h.LayoutBounds != h.RasterBounds)
            {
                return null;
            }

            using (var image = output.RetainNativeImage(context))
            {
                if (output.GetValidatedSurface(context, h, image) is null && output.GetValidatedGraph(context, h, image) is null)
                {
                    DirectXPointChainRequest.ProbeForTests?.Invoke("input-proof-declined");
                    return null;
                }
            }

            DirectXFrameInputLease? acquired = null;
            DirectXPointChainSession.Claim? claim = null;
            var errors = new List<Exception>();
            try
            {
                acquired = output.AcquireInput(context);
                pointChain ??= new(identity, context, uses, canonical, numericPolicy: NumericPolicy);
                claim = pointChain.TryPrepare(new StageTransaction(transaction, acquired), plans, requireMembership);
                if (claim is null)
                {
                    using var unused = acquired.TryCreateValidatedAlias(context, transaction.Effect);
                }
                Require(transaction);
            }
            catch (Exception primary) { errors.Add(primary); }
            Return(acquired, errors);
            if (errors.Count != 0)
            {
                Return(claim, errors);
                Throw(errors, transaction.Cancellation);
            }
            return claim;
        }
        internal DirectXRgbPointChainSession.Claim? TryPrepareRgbPointChain(IManagedEffectTransaction transaction, IColorFrame input,
            IReadOnlyList<DirectXRgbPointChainPlan> plans, DirectXStaticEffectOutputCache.Budget budget, Action membership)
        {
            Require(transaction);
            var output = RequireOutput(input);
            DirectXFrameInputLease? acquired = null;
            DirectXRgbPointChainSession.Claim? claim = null;
            var errors = new List<Exception>();
            try
            {
                acquired = output.AcquireInput(context);
                acquired.AcknowledgeMetadataOnly();
                rgbPointChain ??= new(identity, context, uses, NumericPolicy);
                claim = rgbPointChain.TryPrepare(new StageTransaction(transaction, acquired), plans, budget, membership);
                if (claim is null)
                {
                    using var unused = acquired.TryCreateValidatedFormatAlias(context, transaction.Effect);
                }
                Require(transaction);
            }
            catch (Exception e) { errors.Add(e); }
            Return(acquired, errors);
            if (errors.Count > 0)
            {
                Return(claim, errors);
                Throw(errors, transaction.Cancellation);
            }
            return claim;
        }
        /// <summary>機能 SDK がグラフを構築するための、所有権付きのネイティブコンテキストです。評価権限は現在の Update に従います。</summary>
        public ID2D1DeviceContext RetainContext(IManagedEffectTransaction transaction)
        {
            Require(transaction);
            return identity.RetainContext(context);
        }
        internal IColorFrame AcquireCanonical(IManagedEffectTransaction transaction)
        {
            Require(transaction);
            var input = (DirectXFrameInputLease)transaction.Input;
            if (input.Info.Frame != transaction.Frame || input.Info.Context != transaction.Context)
            {
                throw new InvalidOperationException("Canonical input differs from its Update.");
            }

            var result = input.TryCreateValidatedAlias(context, transaction.Effect, allowCstOwned: cstDiagnosticPixelsOnly);
            if (result is null)
            {
                return ExecuteIdentity(transaction);
            }

            try
            {
                Require(transaction);
                return result;
            }
            catch (Exception failure)
            {
                try
                {
                    result.Dispose();
                }
                catch (Exception cleanup) { throw new AggregateException(failure, cleanup); }
                throw;
            }
        }
        public IColorFrame ExecuteIdentity(IManagedEffectTransaction transaction)
            => Identity(transaction, Stage.Identity);
        internal IColorFrame ExecuteRgb(IManagedEffectTransaction transaction, PreparedRgbExecution prepared)
        {
            Require(transaction);
            if (prepared.IsAlias)
            {
                Interlocked.Increment(ref RgbIdentityValidationsForTests);
            }
            else
            {
                Interlocked.Increment(ref RgbDispatchesForTests);
            }

            if (prepared.LegacyExit)
            {
                Interlocked.Increment(ref RgbLegacyExitsForTests);
            }

            if (prepared.NumericPolicy != NumericPolicy)
            {
                throw new InvalidOperationException("rgb-session-numeric-policy-changed");
            }

            if (prepared.Program is not null)
            {
                return Accept(transaction, Get(Stage.Rgb, transaction).TryExecuteRgb(transaction, prepared, out var direct), direct, "rgb");
            }
            // 独立した二つの曲線テーブルには別々の SRV が必要なため、中間結果を FP32 で保持する。
            // スカラーやテーブル一つの変換は、引き続き一回の発行にまとめる。
            var h = transaction.Input.Info;
            var intermediatePeak = h.RgbSemantics!.Luminance == RgbLuminanceState.RelativeWhite
                ? h.Encoding.NominalPeak * prepared.Before.Parameters.SdrWhiteNits : h.Encoding.NominalPeak;
            if (!double.IsFinite(intermediatePeak))
            {
                throw new NotSupportedException("rgb-intermediate-peak-overflow");
            }

            var description = RgbFrameDescriptionResolver.Create(transaction.Definitions, ColorEncoding.Canonical,
                EffectReferenceKind.DisplayReferred, RgbLuminanceState.Absolute, 100, intermediatePeak);
            var geometry = new FrameRasterGeometry(h.SemanticBounds, h.DrawingBounds, h.LayoutBounds);
            var original = prepared.Request;
            var operation = original?.OperationToken ?? "rgb-baseline-legacy";
            var request = new RgbFrameRequest(h.Frame, operation, original?.ProjectGeneration ?? 1, original?.TargetGeneration ?? 1,
                FrameStage.ProcessedRgb, ColorEncoding.Canonical, description.Pixels, description.Semantics, PixelFormat.Rgba32Float, DrawPrecision.Float32,
                new(geometry.StorageWidth, geometry.StorageHeight), h.SemanticBounds, geometry.RasterBounds, h.LayoutBounds, geometry.RasterBounds);
            var first = PreparedRgbExecution.Create(h, request, transaction.Definitions,
                h.RgbSemantics!.Luminance == RgbLuminanceState.RelativeWhite ? prepared.Before.Parameters.SdrWhiteNits : null, prepared.NumericPolicy, rgbPlans, programs: RgbPrograms);
            DirectXTransformOutputLease? intermediate = null;
            DirectXFrameInputLease? input = null;
            IColorFrame? result = null;
            var errors = new List<Exception>();
            try
            {
                intermediate = (DirectXTransformOutputLease)Accept(transaction,
                    Get(Stage.RgbDecode, transaction).TryExecuteRgb(transaction, first, out var decoded), decoded, "rgb-decode");
                input = intermediate.AcquireInput(context);
                var staged = new StageTransaction(transaction, input);
                var second = original is null
                    ? PreparedRgbExecution.ToLegacy(input.Info, transaction.Definitions, null, prepared.NumericPolicy, rgbPlans, programs: RgbPrograms)
                    : PreparedRgbExecution.Create(input.Info, original, transaction.Definitions, null, prepared.NumericPolicy, rgbPlans, prepared.LinearMappingSource, RgbPrograms, prepared.ToneLut);
                result = Accept(transaction, Get(Stage.RgbEncode, transaction).TryExecuteRgb(staged, second, out var encoded), encoded, "rgb-encode");
            }
            catch (Exception error) { errors.Add(error); }
            Return(input, errors);
            Return(intermediate, errors);
            if (errors.Count != 0)
            {
                Return(result, errors);
                Throw(errors, transaction.Cancellation);
            }
            return result!;
        }
        internal IColorFrame ToLegacyCanonical(IManagedEffectTransaction transaction, double? placementWhite = null)
        {
            Require(transaction);
            return ExecuteRgb(transaction, PreparedRgbExecution.ToLegacy(transaction.Input.Info, transaction.Definitions, placementWhite, NumericPolicy, rgbPlans, programs: RgbPrograms));
        }
        internal IColorFrame ToLegacyCanonical(IManagedEffectTransaction transaction, IColorFrame input)
        {
            Require(transaction);
            var output = RequireOutput(input);
            if (output.Info.RgbSemantics?.Luminance != RgbLuminanceState.Absolute)
            {
                throw new NotSupportedException("rgb-adapter-requires-placed-absolute-output");
            }

            DirectXFrameInputLease? acquired = null;
            IColorFrame? result = null;
            var errors = new List<Exception>();
            try
            {
                acquired = output.AcquireInput(context);
                var staged = new StageTransaction(transaction, acquired);
                result = ExecuteRgb(staged, PreparedRgbExecution.ToLegacy(acquired.Info, transaction.Definitions, null, NumericPolicy, rgbPlans, programs: RgbPrograms));
            }
            catch (Exception error) { errors.Add(error); }
            Return(acquired, errors);
            if (errors.Count != 0)
            {
                Return(result, errors);
                Throw(errors, transaction.Cancellation);
            }
            return result!;
        }
        internal IColorFrame AcquireActual(IManagedEffectTransaction transaction)
        {
            Require(transaction);
            var input = (DirectXFrameInputLease)transaction.Input;
            var alias = input.TryCreateValidatedFormatAlias(context, transaction.Effect);
            return alias ?? (input.Info.RgbSemantics is not null ?
                ExecuteRgb(transaction, PreparedRgbExecution.ActualIdentity(input.Info, transaction.Definitions, NumericPolicy)) : ValidateRepresentation(transaction));
        }
        internal IColorFrame ConvertRgb(IManagedEffectTransaction transaction, IColorFrame input, EffectColorDescription target, string? linearMapping = null, PqIndexedRgbToneLut? toneLut = null)
        {
            ValidateFrame(transaction, input);
            using var acquired = RequireOutput(input).AcquireInput(context);
            var prepared = PreparedRgbExecution.ForEffect(acquired.Info, target, transaction.Definitions, transaction.Effect.ContextGeneration,
                transaction.Effect.OperationGeneration, NumericPolicy, rgbPlans, linearMapping, RgbPrograms, toneLut);
            return ExecuteRgb(new StageTransaction(transaction, acquired), prepared);
        }
        internal IColorFrame ReinterpretRgb(IManagedEffectTransaction transaction, IColorFrame input, EffectColorDescription selected)
        {
            ValidateFrame(transaction, input);
            return Derive(transaction, RequireOutput(input), null, null, selected.Pixels, selected.Encoding, selected.RgbSemantics);
        }
        private IColorFrame ValidateRepresentation(IManagedEffectTransaction transaction)
        {
            if (transaction.Input.Info.RgbSemantics is not null)
            {
                return ExecuteRgb(transaction, PreparedRgbExecution.ActualIdentity(transaction.Input.Info, transaction.Definitions, NumericPolicy));
            }

            var status = Get(Stage.Representation, transaction).TryExecuteFormatIdentity(transaction, canonical, out var output);
            return Accept(transaction, status, output, "representation");
        }
        internal IColorFrame RetainValidatedRepresentation(IManagedEffectTransaction transaction, IColorFrame output)
        {
            ValidateFrame(transaction, output);
            var native = RequireOutput(output);
            using var image = native.RetainNativeImage(context);
            if (native.Info.RgbSemantics is not null || native.GetValidatedSurface(context, native.Info, image) is not null || native.GetValidatedGraph(context, native.Info, image) is not null)
            {
                return output.Retain();
            }

            using var input = native.AcquireInput(context);
            return ValidateRepresentation(new StageTransaction(transaction, input));
        }
        public IColorFrame ExecuteEncoding(IManagedEffectTransaction transaction, IColorFrame input,
            ResolvedRgbEncodingPlan plan, ColorEncodingDirection direction)
        {
            ArgumentNullException.ThrowIfNull(plan);
            Require(transaction);
            return ExecutePrepared(transaction, input, GpuEncodingProgram.GenerateResolvedForRuntime(plan), direction,
                direction == ColorEncodingDirection.Encode ? Stage.Encode : Stage.Decode);
        }
        public bool TryExecuteReinterpret(IManagedEffectTransaction transaction, IColorFrame input,
            ResolvedRgbEncodingPlan before, ResolvedRgbEncodingPlan after, out IColorFrame? output)
        {
            Require(transaction);
            ArgumentNullException.ThrowIfNull(before);
            ArgumentNullException.ThrowIfNull(after);
            output = null;
            var h = input.Info;
            if (!h.PixelEncoding.IsCanonical || h.Stage != FrameStage.CanonicalWorking || h.SemanticBounds != h.RasterBounds || h.DrawingBounds != h.RasterBounds
                || before.Plan.Transfer.Red.Kind != ChannelCurveKind.ScalarAst || after.Plan.Transfer.Red.Kind != ChannelCurveKind.ScalarAst
                || before.Plan.Transfer.TableData is not null || after.Plan.Transfer.TableData is not null)
            {
                return false;
            }

            if (!ReferenceEquals(before, preparedBefore) || !ReferenceEquals(after, preparedAfter))
            {
                var program = GpuEncodingProgram.GenerateReinterpret(before, after);
                preparedBefore = before;
                preparedAfter = after;
                preparedReinterpret = program;
            }
            if (preparedReinterpret is null)
            {
                return false;
            }

            output = ExecutePrepared(transaction, input, preparedReinterpret, ColorEncodingDirection.Decode, Stage.Reinterpret);
            return true;
        }
        /// <summary>現在色の復号と符号化、選択色の復号を、それぞれ Half の丸めと検証順を保って
        /// 一回の内部ディスパッチにまとめます。エフェクト境界の検証はこのディスパッチで済ませます。
        /// false の場合は入力を維持するため、呼び出し側で元の段階別経路を実行してください。</summary>
        public bool TryExecuteEncodedReinterpret(IManagedEffectTransaction transaction, IColorFrame input,
            ResolvedRgbEncodingPlan before, ResolvedRgbEncodingPlan after, out IColorFrame? output)
        {
            Require(transaction);
            ArgumentNullException.ThrowIfNull(before);
            ArgumentNullException.ThrowIfNull(after);
            output = null;
            var h = input.Info;
            if (h.PixelEncoding.IsCanonical || !h.PixelEncoding.Equals(new ColorEncoding(before.Plan.Encoding, before.Plan.Parameters)) || h.Encoding != before.Description
                || h.SemanticBounds != h.RasterBounds || h.DrawingBounds != h.RasterBounds || h.LayoutBounds != h.RasterBounds)
            {
                return false;
            }

            if (!ReferenceEquals(before, encodedBefore) || !ReferenceEquals(after, encodedAfter))
            {
                encodedProgram = GpuEncodingProgram.GenerateEncodedReinterpret(before, after);
                encodedBefore = before;
                encodedAfter = after;
            }
            if (encodedProgram is null)
            {
                return false;
            }

            output = ExecutePrepared(transaction, input, encodedProgram, ColorEncodingDirection.Decode, Stage.EncodedReinterpret);
            return true;
        }
        internal bool TryExecuteConversion(IManagedEffectTransaction transaction, IColorFrame input,
            ResolvedRgbEncodingPlan before, ResolvedRgbEncodingPlan after, out IColorFrame? output)
        {
            Require(transaction);
            output = null;
            var h = input.Info;
            if (h.PixelEncoding.IsCanonical || h.SemanticBounds != h.RasterBounds || h.DrawingBounds != h.RasterBounds
                || h.LayoutBounds != h.RasterBounds)
            {
                return false;
            }

            if (!ReferenceEquals(before, conversionBefore) || !ReferenceEquals(after, conversionAfter))
            {
                conversionProgram = GpuEncodingProgram.GenerateConversion(before, after);
                conversionBefore = before;
                conversionAfter = after;
            }
            if (conversionProgram is null)
            {
                return false;
            }

            output = ExecutePrepared(transaction, input, conversionProgram, ColorEncodingDirection.Encode, Stage.Conversion);
            return true;
        }
        private IColorFrame ExecutePrepared(IManagedEffectTransaction transaction, IColorFrame input,
            GpuEncodingProgram program, ColorEncodingDirection direction, Stage stage)
        {
            DirectXFrameInputLease? acquired = null;
            IColorFrame? result = null;
            var errors = new List<Exception>();
            try
            {
                acquired = input is DirectXTransformOutputLease native ? RequireOutput(native).AcquireInput(context) : null;
                var tx = new StageTransaction(transaction, acquired ?? input);
                var status = Get(stage, transaction)
                    .TryExecuteEncoding(tx, program, direction, out var output);
                result = Accept(transaction, status, output, "encoding");
            }
            catch (Exception error) { errors.Add(error); }
            Return(acquired, errors);
            if (errors.Count != 0)
            {
                Return(result, errors);
                Throw(errors, transaction.Cancellation);
            }
            return result!;
        }
        /// <summary>明示的な再解釈は新しい資源を発行し、元の生成側を保持します。
        /// 借用中のヘッダーを維持し、発行元と現在の Update の権限は既存のものを使います。</summary>
        public IColorFrame Reinterpret(IManagedEffectTransaction transaction, IColorFrame encoded, ResolvedRgbEncodingPlan selected)
        {
            Require(transaction);
            ArgumentNullException.ThrowIfNull(selected);
            var native = RequireOutput(encoded);
            var frozen = native.Info;
            if (frozen.Stage != FrameStage.OutputEncodedRgb || frozen.PixelEncoding.IsCanonical)
            {
                throw new NotSupportedException("Reinterpretation requires an encoded RGB output.");
            }

            return Derive(transaction, native, null, selected);
        }
        /// <summary>createOwnedGraph は独立した COM 画像を返します。発行する出力がグラフと
        /// 上流の参照を所有し、候補の検証と返却は共通の実行器が処理します。</summary>
        public IColorFrame ExecuteDerived(IManagedEffectTransaction transaction, IColorFrame canonicalInput,
            Func<ID2D1Image, ID2D1Image> createOwnedGraph)
        {
            Require(transaction);
            ArgumentNullException.ThrowIfNull(createOwnedGraph);
            var native = RequireOutput(canonicalInput);
            if (!native.Info.PixelEncoding.IsCanonical || native.Info.Stage != FrameStage.CanonicalWorking)
            {
                throw new NotSupportedException("Derived point operation requires Canonical input.");
            }

            IColorFrame? derived = null, result = null;
            DirectXFrameInputLease? input = null;
            var errors = new List<Exception>();
            try
            {
                derived = Derive(transaction, native, createOwnedGraph, null);
                input = ((DirectXTransformOutputLease)derived).AcquireInput(context);
                result = Identity(new StageTransaction(transaction, input), Stage.Mapping);
            }
            catch (Exception error) { errors.Add(error); }
            Return(input, errors);
            Return(derived, errors);
            if (errors.Count != 0)
            {
                Return(result, errors);
                Throw(errors, transaction.Cancellation);
            }
            return result!;
        }
        /// <summary>既に利用を終えたスロットで画素単位のグラフを実行し、遅延評価の画素を保持します。</summary>
        public bool TryExecutePointOperation(IManagedEffectTransaction transaction, IColorFrame canonicalInput,
            string operationKey, Func<ID2D1Effect> createEffect, Action<ID2D1Effect> configureEffect, out IColorFrame? output)
            => TryExecutePointOperation(transaction, canonicalInput, operationKey, createEffect, configureEffect, out output, null);
        internal bool TryExecutePointOperation(IManagedEffectTransaction transaction, IColorFrame canonicalInput,
            string operationKey, Func<ID2D1Effect> createEffect, Action<ID2D1Effect> configureEffect, out IColorFrame? output, DirectXFollowingEncodingRequest? following, bool sampleLocalSnapshotValidation = false)
        {
            Require(transaction);
            ArgumentException.ThrowIfNullOrWhiteSpace(operationKey);
            ArgumentNullException.ThrowIfNull(createEffect);
            ArgumentNullException.ThrowIfNull(configureEffect);
            var native = RequireOutput(canonicalInput);
            var h = native.Info;
            output = null;
            if (!CanExecutePointOperation(h))
            {
                return false;
            }

            DirectXFrameInputLease? input = null;
            IColorFrame? result = null;
            var errors = new List<Exception>();
            try
            {
                input = native.AcquireInput(context);
                var tx = new StageTransaction(transaction, input);
                var status = Get(Stage.Mapping, transaction).TryExecutePointOperation(tx, canonical, operationKey, createEffect, configureEffect, out var candidate, following, sampleLocalSnapshotValidation);
                result = Accept(transaction, status, candidate, "point-operation");
            }
            catch (Exception error) { errors.Add(error); }
            Return(input, errors);
            if (errors.Count != 0)
            {
                Return(result, errors);
                Throw(errors, transaction.Cancellation);
            }
            output = result!;
            return true;
        }
        // 入力の恒等変換と画素単位の出力をまとめて検証する。
        // 中間借用は発行せず、二つの厳密な検証結果を受け入れて一度だけ公開する。
        internal bool TryExecuteInitialPointOperation(IManagedEffectTransaction transaction,
            string operationKey, Func<ID2D1Effect> createEffect, Action<ID2D1Effect> configureEffect, out IColorFrame? output, DirectXFollowingEncodingRequest? following = null)
        {
            Require(transaction);
            ArgumentException.ThrowIfNullOrWhiteSpace(operationKey);
            ArgumentNullException.ThrowIfNull(createEffect);
            ArgumentNullException.ThrowIfNull(configureEffect);
            output = null;
            if (!CanExecutePointOperation(transaction.Input.Info))
            {
                return false;
            }

            var status = Get(Stage.InitialMapping, transaction).TryExecuteInitialPointOperation(transaction, canonical,
                operationKey, createEffect, configureEffect, out var candidate, following);
            output = Accept(transaction, status, candidate, "initial-point-operation");
            return true;
        }
        public static bool CanExecutePointOperation(ColorFrameInfo h)
            => DirectXColorEncodingFrameFactory.CanExecutePointOperation(h);
        /// <summary>COM の保管領域を返します。返したグラフを評価する権限は現在の Update に従います。</summary>
        public ID2D1Image RetainOutputImage(IManagedEffectTransaction transaction, IColorFrame output)
        {
            Require(transaction);
            return RequireOutput(output).RetainNativeImage(context);
        }
        internal void ValidateFrame(IManagedEffectTransaction transaction, IColorFrame output)
        {
            Require(transaction);
            var h = RequireOutput(output).Info;
            if (h.Frame != transaction.Frame || h.Context != transaction.Context || h.Effect != transaction.Effect)
            {
                throw new InvalidOperationException("Effect frame belongs to a different Update.");
            }
        }
        internal IColorFrame ValidateCanonical(IManagedEffectTransaction transaction, IColorFrame output)
        {
            ValidateFrame(transaction, output);
            using var input = RequireOutput(output).AcquireInput(context);
            return Identity(new StageTransaction(transaction, input), Stage.Mapping);
        }
        internal IColorFrame CreateEffectGraph(IManagedEffectTransaction transaction, IColorFrame input,
            EffectColorDescription output, Func<ID2D1Image, ID2D1Image> createOwnedGraph)
        {
            ValidateFrame(transaction, input);
            ArgumentNullException.ThrowIfNull(createOwnedGraph);
            return Derive(transaction, RequireOutput(input), createOwnedGraph, null, output.Pixels, output.Encoding, output.RgbSemantics);
        }

        internal ID2D1Image CreateIccDecodeGraph(ID2D1Image image, IccRgbProfile profile)
            => PublicRgbImageExecution.CreateIccDecodeGraph(context, image, profile, toSrgb: false, identity);

        internal IColorFrame CreatePublishedGraph(IManagedEffectTransaction transaction, IColorFrame input,
            EffectColorDescription output, FrameLease published)
        {
            ValidateFrame(transaction, input);
            var upstream = RequireOutput(input);
            var image = published.GetImage();
            return Derive(transaction, upstream, _ => image.QueryInterface<ID2D1Image>(), null, output.Pixels,
                output.Encoding, output.RgbSemantics, published.RetainNativeStorage(), allowEmptyDrawing: true,
                publishedColor: output.FrozenColor, iccColor: published.Frame.Color as IccRgbFrameColor,
                publishedOrigin: published.Frame.ColorOrigin);
        }

        internal IColorFrame CreatePublishedEmptyGraph(IManagedEffectTransaction transaction, IColorFrame input, EffectColorDescription output)
        {
            ValidateFrame(transaction, input);
            return Derive(transaction, RequireOutput(input), _ =>
            {
                using var empty = context.CreateCommandList();
                empty.Close();
                return empty.QueryInterface<ID2D1Image>();
            }, null, output.Pixels, output.Encoding, output.RgbSemantics, allowEmptyDrawing: true);
        }
        private DirectXTransformOutputLease RequireOutput(IColorFrame output)
        {
            if (output is not DirectXTransformOutputLease native || !native.IsIssuedBy(identity, context)
                || native.Info.Frame.Root != root || native.Info.Frame.Source != source)
            {
                throw new InvalidOperationException("Effect stage output differs from its issued environment.");
            }

            return native;
        }
        private IColorFrame Identity(IManagedEffectTransaction transaction, Stage stage)
        {
            Require(transaction);
            var status = Get(stage, transaction).TryExecuteSharedIdentity(transaction, canonical, out var output);
            return Accept(transaction, status, output, "identity");
        }
        private IColorFrame Accept(IManagedEffectTransaction transaction, CompositeFrameStatus status, DirectXTransformOutputLease? output, string stage)
        {
            try
            {
                Require(transaction);
                if (status == CompositeFrameStatus.Busy)
                {
                    throw new EffectFrameBusyException("Effect " + stage + " slots are busy.");
                }

                return status == CompositeFrameStatus.Success && output is not null ? output
                : throw new InvalidOperationException("Effect " + stage + " stage unavailable: " + status);
            }
            catch (Exception failure) { try { output?.Dispose(); } catch (Exception cleanup) { throw new AggregateException(failure, cleanup); } throw; }
        }
        private DirectXColorEncodingSession Get(Stage stage, IManagedEffectTransaction transaction)
        {
            if (stages.TryGetValue(stage, out var result))
            {
                return result;
            }

            var effectDomain = domain switch
            {
                ExecutionDomain.Preview => ExecutionDomain.EffectPreview,
                ExecutionDomain.Export => ExecutionDomain.EffectExport,
                _ => throw new NotSupportedException("Effect execution domain unavailable.")
            };
            var candidate = new DirectXColorEncodingSession(root, source, effectDomain, _ => new(identity, context, uses, (_, image) => image.QueryInterface<ID2D1Image>())
            {
                CstDiagnosticPixelsOnly = cstDiagnosticPixelsOnly,
                NumericPolicy = NumericPolicy,
                RgbStorageBudget = stage is Stage.Rgb or Stage.RgbDecode or Stage.RgbEncode ? RgbStorageBudget ?? ownRgbStorageBudget : null
            },
                // 次の Update を作る間、直前のネイティブグラフが三つの表現を保持する場合がある。
                // ビューは Update ごとに上限を設け、保管領域は共通の容量枠を使う。
                // 両フレームが重なるときだけ保管領域が増える。
                allocateOnDemand: false, maximumSlots: stage == Stage.Rgb ? 6 : 3);
            try
            {
                Require(transaction);
                stages.Add(stage, candidate);
                return candidate;
            }
            catch (Exception failure) { try { candidate.Dispose(); } catch (Exception cleanup) { throw new AggregateException(failure, cleanup); } throw; }
        }
        private DirectXTransformOutputLease Derive(IManagedEffectTransaction transaction, DirectXTransformOutputLease upstream,
            Func<ID2D1Image, ID2D1Image>? createGraph, ResolvedRgbEncodingPlan? reinterpretation,
            PixelEncoding? outputDescription = null, ColorEncoding? outputEncoding = null, RgbColorSemantics? outputRgb = null,
            IDirectXFrameNativeStorage? ownedStorage = null, bool allowEmptyDrawing = false,
            RgbColorDescription? publishedColor = null, IccRgbFrameColor? iccColor = null, ColorOrigin? publishedOrigin = null)
        {
            var errors = new List<Exception>();
            DirectXCompletionMarker? marker = null;
            DirectXTransformOutputLease.Consumer? consumer = null;
            IFrameUpdateHold? hold = null;
            ID2D1Image? graph = null, layout = null;
            IColorFrame? owned = null;
            DirectXTransformOutputLease? output = null;
            try
            {
                Require(transaction);
                var frozen = upstream.Info;
                if (frozen.Frame != transaction.Frame || frozen.Context != transaction.Context || frozen.Effect != transaction.Effect)
                {
                    throw new InvalidOperationException("Derived effect stage changed frame or effect.");
                }

                if (!upstream.Use.TryHoldUpdate(transaction.Frame, transaction.Context, out hold))
                {
                    throw new InvalidOperationException("Effect upstream Update hold unavailable.");
                }

                marker = DirectXCompletionMarker.Acquire(identity, context, reuseResources: true);
                consumer = upstream.RegisterConsumer(marker);
                marker = null;
                upstream.Borrow(context, hold!, consumer, (image, originalLayout) =>
                {
                    Require(transaction);
                    graph = createGraph is null ? image.QueryInterface<ID2D1Image>() : createGraph(image);
                    if (graph is null || graph.NativePointer == 0 || ReferenceEquals(graph, image))
                    {
                        throw new InvalidOperationException("Effect graph factory must return an owned image.");
                    }

                    layout = originalLayout.QueryInterface<ID2D1Image>();
                    Require(transaction);
                });
                if (consumer.Enqueue(transaction.Context) != CompositeFrameStatus.Success)
                {
                    throw new InvalidOperationException("Effect graph producer query rejected.");
                }

                Poll(() => consumer.Poll(transaction.Context));
                Require(transaction);
                var bounds = context.GetImageLocalBounds(graph!);
                Require(transaction);
                var drawing = new FrameBounds(bounds.Left, bounds.Top, bounds.Right, bounds.Bottom);
                if (allowEmptyDrawing && FrameRasterGeometry.IsEmpty(drawing))
                {
                    // 空グラフをつなぐ場合も、後続の作業面の寸法は上流の配置に従います。
                    // グラフ自身には画素がないため、前の更新や透明色で描画を置き換えません。
                    drawing = frozen.DrawingBounds;
                }

                var geometry = new FrameRasterGeometry(frozen.SemanticBounds, drawing, frozen.LayoutBounds);
                owned = upstream.Retain();
                Require(transaction);
                var encoding = outputEncoding ?? (reinterpretation is null ? frozen.PixelEncoding : ColorEncoding.FromProgram(reinterpretation.Plan));
                var pixels = outputDescription ?? frozen.Encoding;
                var meaning = outputRgb ?? frozen.RgbSemantics;
                var color = publishedColor ?? (meaning is null ? null : frozen.ColorOrNull is { } known && encoding.Equals(frozen.PixelEncoding)
                    && pixels == frozen.Encoding && meaning == frozen.RgbSemantics ? known :
                    RgbFrameDescriptionResolver.Freeze(transaction.Definitions, encoding, pixels, meaning));
                output = DirectXTransformOutputLease.Create(identity, context, graph!, layout!, resource => meaning is { } rgb ? new ColorFrameInfo(rgb, transaction.Frame, frozen.Binding,
                    transaction.Context, resource, FrameStage.ProcessedRgb, outputDescription ?? frozen.Encoding, PixelFormat.Rgba32Float, ImageTransport.DeferredGraph, DrawPrecision.Float32, null, true, false, false,
                    frozen.SemanticBounds, drawing, frozen.LayoutBounds, geometry.RasterBounds, new(geometry.StorageWidth, geometry.StorageHeight), "native-rgb-effect-graph", frozen.Metadata, transaction.Effect, encoding, color: color)
                    { IccColor = iccColor, PublishedColorOrigin = publishedOrigin } : new(transaction.Frame, frozen.Binding,
                    transaction.Context, resource, outputEncoding is not null ? (encoding.IsCanonical ? FrameStage.CanonicalWorking : FrameStage.OutputEncodedRgb) : reinterpretation is null ? frozen.Stage : FrameStage.OutputEncodedRgb,
                    outputDescription ?? reinterpretation?.Description ?? frozen.Encoding, frozen.PixelFormat, ImageTransport.DeferredGraph, DrawPrecision.Float16, null, true, false, false,
                    frozen.SemanticBounds, drawing, frozen.LayoutBounds, geometry.RasterBounds, new(geometry.StorageWidth, geometry.StorageHeight),
                    reinterpretation is null ? "native-effect-derived-point" : "native-effect-explicit-reinterpretation", frozen.Metadata, transaction.Effect, encoding),
                    uses, consumer.Marker, [owned], ownedStorage, createGraph is null ? upstream.GetValidatedSurface(context, frozen, graph!) : null,
                    createGraph is null ? upstream.GetValidatedGraph(context, frozen, graph!) : null);
                owned = null;
                ownedStorage = null;
                Require(transaction);
            }
            catch (Exception error) { errors.Add(error); }
            foreach (var value in new IDisposable?[] { ownedStorage, owned, graph, layout, consumer, hold, marker })
            {
                Return(value, errors);
            }

            if (errors.Count != 0)
            {
                Return(output, errors);
                Throw(errors, transaction.Cancellation);
            }
            return output!;
        }
        private void Require(IManagedEffectTransaction transaction)
        {
            transaction.Cancellation.ThrowIfCancellationRequested();
            if (!Matches(transaction) || transaction is not IFrameUpdateReadAuthority authority || !authority.IsCurrent
                || transaction.Input is not DirectXFrameInputLease input)
            {
                throw new InvalidOperationException("Effect session Update authority or native environment closed.");
            }

            var environment = input.RequireEnvironment(context);
            if (!ReferenceEquals(environment.Identity, identity) || !ReferenceEquals(environment.Uses, uses))
            {
                throw new InvalidOperationException("Effect session issuer or Pipeline factory changed.");
            }

            transaction.Cancellation.ThrowIfCancellationRequested();
            if (!transaction.IsCurrent || !authority.IsCurrent)
            {
                throw new InvalidOperationException("Effect session changed during observation.");
            }
        }
        private static GpuEncodingProgram CreateCanonical()
        {
            var catalog = SharedColorPresetCatalog.GetBuiltIn();
            return GpuEncodingProgram.GenerateForRuntime(ColorEncodingCompiler.Compile(new ColorDefinitionView(catalog), catalog.GetDocument("bt2020-d65-linear").Reference(DefinitionScope.Catalog)));
        }
        private static void Poll(Func<CompositeFrameStatus> poll)
        {
            var timer = Stopwatch.StartNew();
            CompositeFrameStatus value;
            while ((value = poll()) == CompositeFrameStatus.Busy)
            {
                if (timer.Elapsed > TimeSpan.FromSeconds(10))
                {
                    throw new TimeoutException("Effect graph producer completion unknown.");
                }

                Thread.Yield();
            }
            if (value != CompositeFrameStatus.Success)
            {
                throw new InvalidOperationException("Effect graph producer failed: " + value);
            }
        }
        internal static void Return(IDisposable? value, List<Exception> errors)
        {
            try
            {
                value?.Dispose();
            }
            catch (Exception error)
            {
                errors.Add(error);
                if (value is not null)
                {
                    lock (failedGate)
                    {
                        failed.Add(value);
                    }
                }
            }
        }
        internal static void Throw(List<Exception> errors, CancellationToken cancellation)
        {
            if (errors.Count == 1)
            {
                ExceptionDispatchInfo.Capture(errors[0]).Throw();
            }

            if (errors[0] is OperationCanceledException cancelled && cancelled.CancellationToken == cancellation)
            {
                throw new OperationCanceledException("Effect execution cancelled; cleanup failed.", new AggregateException(errors), cancellation);
            }

            throw new AggregateException("Effect execution and cleanup failed.", errors);
        }
        public void Dispose()
        {
            if (closed)
            {
                return;
            }

            closed = true;
            preparedBefore = null;
            preparedAfter = null;
            preparedReinterpret = null;
            var errors = new List<Exception>();
            // 後段の出力は上流を保持するため、個々の完了を待つ前に全段の終了処理を始める。
            foreach (var stage in stages.Values)
            {
                try
                {
                    stage.Drain();
                }
                catch (Exception error)
                {
                    errors.Add(error);
                    lock (failedGate)
                    {
                        failed.Add(stage);
                    }
                }
            }

            Return(pointChain, errors);
            Return(rgbPointChain, errors);
            Return(context, errors);
            completion = Task.WhenAll(stages.Values.Select(stage => stage.Completion)
                .Concat(pointChain is null ? [] : new[] { pointChain.Completion })
                .Concat(rgbPointChain is null ? [] : new[] { rgbPointChain.Completion })
                .Concat(errors.Count == 0 ? [] : new[] { Task.FromException(new AggregateException(errors)) }));
            if (RgbStorageBudget is null)
            {
                ownRgbStorageBudget.Close();
                completion = Task.WhenAll(completion, ownRgbStorageBudget.Completion);
            }
            if (errors.Count != 0)
            {
                Throw(errors, default);
            }
        }
        private sealed class StageTransaction(IManagedEffectTransaction original, IColorFrame input) : IManagedEffectTransaction, IFrameUpdateReadAuthority
        {
            public FrameStamp Frame => original.Frame; public EffectExecutionStamp Effect => original.Effect; public ExecutionContextStamp Context => original.Context;
            public IColorFrame Input { get; } = input; public EffectColorState CurrentColorState => original.CurrentColorState;
            public ColorEncoding? ProjectProcessingEncoding => original.ProjectProcessingEncoding;
            public ManagedEffectProcessingSemantics? ProjectProcessingSemantics => original.ProjectProcessingSemantics;
            public HostDrawResultId DrawResult => original.DrawResult; public IColorDefinitionView Definitions => original.Definitions;
            public bool IsCurrent => original is IFrameUpdateReadAuthority authority && authority.IsCurrent && original.IsCurrent;
            public CancellationToken Cancellation => original.Cancellation;
        }
    }
}
