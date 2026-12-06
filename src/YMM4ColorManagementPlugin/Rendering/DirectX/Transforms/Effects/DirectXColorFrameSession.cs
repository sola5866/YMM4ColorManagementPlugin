using YMM4ColorManagementPlugin.Rendering.DirectX.Transforms.Encoding;
using YMM4ColorManagementPlugin.Rendering.DirectX.Transforms.PointChains;
using YukkuriMovieMaker.Commons;
using YMM4ColorManagementPlugin.PluginApi.Bindings;
using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.Color;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.ColorModel.Mathematics;
using YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames;
using YMM4ColorManagementPlugin.PluginApi;
using YukkuriMovieMaker.Player.Video;
using EffectInputDescription = YMM4ColorManagementPlugin.PluginApi.Effects.EffectInputDescription;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Transforms.Effects
{
    /// <summary>処理器が所有する変換スロットです。アクセス用のオブジェクトは、発行元の Update 中だけ有効です。</summary>
    internal sealed class DirectXColorFrameSession : IDisposable
    {
        private DirectXEffectSession? native;
        private readonly ColorEncodingPlanCache colorPlans = new();
        private readonly List<Task> retired = [];
        private bool closed;
        private DirectXColorFrameAccess? active;
        private bool rgbMode;
        private readonly DirectXStaticEffectOutputCache.Budget rgbStorageBudget = new(int.MaxValue, long.MaxValue);
        internal long RgbRetainedBytesForTests => rgbStorageBudget.Bytes;
        internal DirectXStaticEffectOutputCache.Budget RgbStorageBudgetForChain => rgbStorageBudget;
        public Task Completion => Task.WhenAll(retired.Concat(native is null ? [] : new[] { native.Completion }).Append(closed ? rgbStorageBudget.Completion : Task.CompletedTask));

        private bool cstDiagnosticPixelsOnly;
        public IVideoEffectColorFrames Open(IManagedEffectTransaction transaction) => Open(transaction, false);
        internal IVideoEffectColorFrames Open(IManagedEffectTransaction transaction, bool cstDiagnosticPixelsOnly,
            bool preserveRepresentations = false, EffectColorDescription? inputColor = null, bool preferCanonicalOutput = false, EffectFrameRouteSelection? route = null,
            NumericPixelPolicy numericPolicy = NumericPixelPolicy.StandardCompatible)
        {
            ObjectDisposedException.ThrowIf(closed, this);
            if (preserveRepresentations)
            {
                cstDiagnosticPixelsOnly = false;
            }

            if (active is not null)
            {
                throw new InvalidOperationException("Color frame Update reentry.");
            }

            if (native is not null && (rgbMode || !native.Matches(transaction) || this.cstDiagnosticPixelsOnly != cstDiagnosticPixelsOnly
                || inputColor?.RgbSemantics is not null && native.NumericPolicy != numericPolicy))
            {
                Retire();
            }

            rgbMode = false;
            this.cstDiagnosticPixelsOnly = cstDiagnosticPixelsOnly;
            native ??= new(transaction, cstDiagnosticPixelsOnly)
            {
                RgbStorageBudget = inputColor?.RgbSemantics is not null ? rgbStorageBudget : null,
                NumericPolicy = inputColor?.RgbSemantics is not null ? numericPolicy : NumericPixelPolicy.StandardCompatible
            };
            return active = preserveRepresentations ? new DirectXNegotiatedColorFrameAccess(transaction, native, colorPlans, inputColor, preferCanonicalOutput, route)
                : new DirectXColorFrameAccess(transaction, native, colorPlans, false, inputColor, false);
        }
        internal IVideoEffectColorFrames OpenRgb(IManagedEffectTransaction transaction, RgbFrameRequest preparedRequest,
            double? relativePlacementWhiteNits = null, NumericPixelPolicy numericPolicy = NumericPixelPolicy.StandardCompatible)
        {
            ObjectDisposedException.ThrowIf(closed, this);
            ArgumentNullException.ThrowIfNull(preparedRequest);
            if (active is not null)
            {
                throw new InvalidOperationException("Color frame Update reentry.");
            }

            if (native is not null && (!rgbMode || !native.Matches(transaction) || native.NumericPolicy != numericPolicy))
            {
                Retire();
            }

            rgbMode = true;
            cstDiagnosticPixelsOnly = false;
            native ??= new(transaction, false)
            {
                NumericPolicy = numericPolicy,
                RgbStorageBudget = rgbStorageBudget
            };
            return active = new DirectXRgbColorFrameAccess(transaction, native, colorPlans, preparedRequest, relativePlacementWhiteNits, numericPolicy);
        }
        internal IColorFrame ToLegacyRgb(IVideoEffectColorFrames access, IColorFrame rgb)
        {
            if (!ReferenceEquals(active, access) || active is not DirectXRgbColorFrameAccess actual)
            {
                throw new InvalidOperationException("Different RGB Update.");
            }

            return actual.ToLegacy(rgb);
        }

        /// <summary>この Update を閉じます。保持された GPU 結果と、借用したトランザクションの寿命はそれぞれの所有者が管理します。</summary>
        public void CloseUpdate(IVideoEffectColorFrames access)
        {
            if (!ReferenceEquals(active, access))
            {
                throw new InvalidOperationException("Different color frame Update.");
            }

            var current = active;
            active = null;
            current.Close();
        }

        internal ManagedEffectResult Normalize(IVideoEffectColorFrames access, VideoEffectOutput candidate, bool canonicalize = true)
        {
            if (!ReferenceEquals(active, access))
            {
                throw new InvalidOperationException("Different color frame Update.");
            }

            return active.Normalize(candidate, canonicalize);
        }

        internal void AttachPointChain(IVideoEffectColorFrames access, DirectXPublicRgbPointChainParticipant participant,
            TimelineSourceUsage usage)
        {
            if (!ReferenceEquals(active, access))
            {
                throw new InvalidOperationException("Different color frame Update.");
            }

            active.AttachPointChain(participant, usage);
        }

        private void Retire()
        {
            var old = native;
            native = null;
            colorPlans.Clear();
            if (old is null)
            {
                return;
            }

            try
            {
                old.Dispose();
            }
            finally { retired.Add(old.Completion); }
        }

        public void Dispose()
        {
            if (closed)
            {
                return;
            }

            closed = true;
            try
            {
                var old = active;
                active = null;
                old?.Close();
            }
            finally { try { Retire(); } finally { rgbStorageBudget.Close(); } }
        }
    }

    internal sealed class DirectXNegotiatedColorFrameAccess(IManagedEffectTransaction transaction, DirectXEffectSession session,
        ColorEncodingPlanCache colorPlans, EffectColorDescription? inputColor, bool preferCanonicalOutput, EffectFrameRouteSelection? route = null)
        : DirectXColorFrameAccess(transaction, session, colorPlans, true, inputColor, preferCanonicalOutput, route), IEffectFrameFormatAccess;

    internal sealed class DirectXRgbColorFrameAccess(IManagedEffectTransaction transaction, DirectXEffectSession session,
        ColorEncodingPlanCache plans, RgbFrameRequest bound, double? placementWhite, NumericPixelPolicy policy)
        : DirectXColorFrameAccess(transaction, session, plans, false, null, false), IRgbFrameAccess, IRgbFrameCapability
    {
        private static readonly RgbFrameCapabilities capabilities = new(RgbFrameContract.ContractId,
            [PixelFormat.Rgba32Float], [DrawPrecision.Float32]);
        public RgbFrameCapabilities RgbFrameCapabilities => capabilities;
        public bool TryAcquireFrame(RgbFrameRequest request, out IColorFrame? frame, out RgbFrameAcceptance? acceptance, out string reason)
        {
            Check();
            frame = null;
            acceptance = null;
            reason = "rgb-request-not-bound";
            if (!ReferenceEquals(request, bound))
            {
                return false;
            }

            IColorFrame? owned = null;
            var errors = new List<Exception>();
            var success = false;
            try
            {
                var prepared = PreparedRgbExecution.Create(Transaction.Input.Info, request, Transaction.Definitions, placementWhite, policy, Plans, programs: NativeSession.RgbPrograms);
                owned = NativeSession.ExecuteRgb(Transaction, prepared);
                if (!RgbFrameAcceptance.TryCreate(capabilities, request, owned.Info, request.OperationToken, request.ProjectGeneration,
                    request.TargetGeneration, request.DeliveryPlanFingerprint, out acceptance, out reason))
                {
                    success = false;
                }
                else
                {
                    Check();
                    success = true;
                }
            }
            catch (Exception error) when (error is NotSupportedException or ArgumentException or System.IO.InvalidDataException)
            {
                acceptance = null;
                reason = "rgb-request-unsupported:" + error.Message;
            }
            catch (Exception error) { errors.Add(error); }
            if (!success || errors.Count != 0)
            {
                DirectXEffectSession.Return(owned, errors);
            }

            if (errors.Count != 0)
            {
                acceptance = null;
                DirectXEffectSession.Throw(errors, Transaction.Cancellation);
            }
            if (success)
            {
                frame = owned;
            }

            return success;
        }
        internal IColorFrame ToLegacy(IColorFrame input)
        {
            Check();
            return NativeSession.ToLegacyCanonical(Transaction, input);
        }
    }

    internal class DirectXColorFrameAccess(IManagedEffectTransaction transaction, DirectXEffectSession session, ColorEncodingPlanCache colorPlans,
        bool preserveRepresentations, EffectColorDescription? inputColor, bool preferCanonicalOutput, EffectFrameRouteSelection? route = null) : IVideoEffectColorFrames
    {
        private bool NativeRgb => inputColor?.RgbSemantics is not null;
        internal bool UsesNativeRgb => NativeRgb;
        protected IManagedEffectTransaction Transaction => transaction;
        protected DirectXEffectSession NativeSession => session;
        protected ColorEncodingPlanCache Plans => colorPlans;
        private readonly int thread = Environment.CurrentManagedThreadId;
        private IColorFrame? canonical;
        private IColorFrame? actualInput;
        private bool closed, faulted, normalized;
        private int views;
        private readonly List<CachedInput> inputViews = [];
        private sealed class CachedInput(IColorFrame frame, EffectColorDescription color)
        {
            internal readonly IColorFrame Frame = frame;
            internal readonly EffectColorDescription Color = color;
            internal int Users;
        }
        // 検証済みの同梱正準色実行器に限り、その出力に対応するメタデータの遷移を保つ。
        // 公開 API のエフェクトには共通の遷移を適用する。
        private readonly Dictionary<ResourceStamp, EffectColorDescription> descriptions = [];
        private Dictionary<ResourceStamp, ResourceStamp>? reinterpretedInputs;
        private (DirectXPublicRgbPointChainParticipant Participant, DirectXRgbPointChainRequest Request, TimelineSourceUsage Usage)? pointChain;
        private (VideoEffectOutput Output, EffectColorState Color)? adoptedPointOutput;
        public int MaximumInputViews => 3;

        public EffectFrameSelectionResult SelectInput(EffectFrameFormats formats)
            => Select(formats, false, preserveRepresentations ? DescribeActualInput() : null);

        public EffectFrameSelectionResult SelectOutput(EffectFrameFormatSelection input, EffectFrameFormats formats)
        {
            RequireSelection(input, false);
            if (!input.Acquired)
            {
                throw new InvalidOperationException("Input selection has not been acquired.");
            }

            var result = Select(formats, true, preferCanonicalOutput && !NativeRgb ? Describe(new(ColorEncoding.Canonical,
                new(EffectReferenceKind.DisplayReferred, 100, transaction.Input.Info.Encoding.NominalPeak)), false) : null);
            if (result.Status == EffectFrameStatus.Success)
            {
                input.Consumed = true;
            }

            return result;
        }

        private EffectFrameSelectionResult Select(EffectFrameFormats formats, bool output, EffectColorDescription? available)
        {
            Check();
            ArgumentNullException.ThrowIfNull(formats);
            var candidates = new List<EffectColorDescription>();
            foreach (var request in formats.Requests)
            {
                try
                {
                    var target = request.Representation switch
                    {
                        EffectFrameRepresentation.Inherited => Inherited(),
                        EffectFrameRepresentation.Canonical => new EffectColorTarget(ColorEncoding.Canonical,
                            new(EffectReferenceKind.DisplayReferred, 100, transaction.Input.Info.Encoding.NominalPeak)),
                        _ => request.Target!
                    };
                    if (target.Encoding.IsCanonical)
                    {
                        target = new(ColorEncoding.Canonical,
                            new(EffectReferenceKind.DisplayReferred, 100, transaction.Input.Info.Encoding.NominalPeak));
                    }

                    candidates.Add(NativeRgb && request.Representation == EffectFrameRepresentation.Inherited ? DescribeActualInput() : Describe(target, true));
                }
                catch (NotSupportedException) { /* GPU 作業に着手する前に、宣言された候補を解決する。 */ }
            }
            var planned = output ? route?.Output : route?.Input;
            // 合成や従来の入口では、経路の推定が別の符号化を選んだ場合でも
            // 正準色を優先する。
            var selected = output && preferCanonicalOutput && !NativeRgb ? candidates.FirstOrDefault(c => c.Encoding.IsCanonical) : null;
            selected ??= planned is null ? null : candidates.FirstOrDefault(c => EffectFrameFormatSelector.Same(c, planned));
            selected ??= EffectFrameFormatSelector.Select(candidates, available);
            return selected is null ? EffectFrameSelectionResult.Failure(EffectFrameStatus.Unsupported, "effect-formats-unsupported")
                : EffectFrameSelectionResult.Success(new(this, selected, output));
        }

        private void RequireSelection(EffectFrameFormatSelection selection, bool output)
        {
            Check();
            ArgumentNullException.ThrowIfNull(selection);
            if (!ReferenceEquals(selection.Issuer, this) || selection.IsOutput != output || selection.Consumed)
            {
                throw new InvalidOperationException("Foreign, consumed or incompatible format selection.");
            }
        }

        public EffectFrameAcquireResult AcquireInput(EffectFrameFormatSelection selection)
        {
            RequireSelection(selection, false);
            if (selection.Acquired)
            {
                throw new InvalidOperationException("Input selection already acquired.");
            }

            var result = AcquireInput(EffectFrameRequest.Explicit(new(selection.Actual.Encoding, selection.Actual.Semantics)));
            if (result.Status == EffectFrameStatus.Success)
            {
                if (!EffectFrameFormatSelector.Same(result.View!.Color, selection.Actual))
                {
                    faulted = true;
                    result.View.Dispose();
                    return EffectFrameAcquireResult.Failure(EffectFrameStatus.Faulted, "effect-selected-input-mismatch");
                }
                selection.Acquired = true;
            }
            return result;
        }

        public VideoEffectOutput CreateOutput(EffectFrameFormatSelection selection, IColorFrame output,
            EffectOutputIntent intent, EffectContentChange change = EffectContentChange.Modified, string? mappingId = null)
        {
            ArgumentNullException.ThrowIfNull(output);
            try
            {
                RequireSelection(selection, true);
                selection.Consumed = true;
                if (!EffectFrameFormatSelector.Same(DescribeFrame(output), selection.Actual))
                {
                    throw new InvalidOperationException("Output differs from its selected format.");
                }
            }
            catch { output.Dispose(); throw; }
            return CreateOutput(output, intent, change, mappingId);
        }

        protected void Check()
        {
            transaction.Cancellation.ThrowIfCancellationRequested();
            if (closed || faulted || thread != Environment.CurrentManagedThreadId || !transaction.IsCurrent || !session.Matches(transaction))
            {
                throw new InvalidOperationException("Color frame Update authority closed or faulted.");
            }
        }

        private EffectColorTarget Inherited()
        {
            if (NativeRgb)
            {
                return new(inputColor!.Encoding, inputColor.Semantics);
            }

            var state = transaction.CurrentColorState;
            if (state.ProcessingSemantics is not { ReferenceKind: not EffectReferenceKind.OpaqueLegacyCodeValue } semantics)
            {
                throw new NotSupportedException("effect-inherited-color-unavailable");
            }

            return new(state.ProcessingEncoding, semantics);
        }

        private EffectColorDescription Describe(EffectColorTarget target, bool inverse, PixelEncoding? actual = null)
        {
            if (NativeRgb)
            {
                if (target.Encoding.Equals(inputColor!.Encoding)
                    && SameSemantics(target.Semantics, inputColor.Semantics))
                {
                    return inputColor;
                }

                var resolved = colorPlans.DescribeActual(transaction.Definitions, target, inverse);
                if (actual is not null && actual != resolved.Pixels)
                {
                    throw new InvalidOperationException("effect-rgb-actual-mismatch");
                }

                return resolved;
            }
            var description = colorPlans.Describe(transaction.Definitions, target, inverse, actual);
            return actual is null && target.Encoding.IsCanonical
                ? new(description.Encoding, CanonicalDescription(target.Semantics.NominalPeakNits), description.Semantics, description.SignalKind)
                : description;
        }

        private static PixelEncoding CanonicalDescription(double peak) => new(ColorPrimaries.Bt2020, ColorTransfer.Linear,
            ColorMatrix.IdentityRgb, ColorRange.FloatUnbounded, 100, peak, 100, AlphaMode.Premultiplied, true, true, true);

        private EffectColorDescription DescribeActualInput()
        {
            Check();
            var header = transaction.Input.Info;
            if (NativeRgb)
            {
                if (!inputColor!.Encoding.Equals(header.PixelEncoding) || inputColor.Pixels != header.Encoding
                    || inputColor.RgbSemantics != header.RgbSemantics || header.PixelFormat != PixelFormat.Rgba32Float)
                {
                    throw new NotSupportedException("effect-rgb-input-description-mismatch");
                }

                return inputColor;
            }
            if (header.PixelEncoding.IsCanonical)
            {
                return Describe(new(ColorEncoding.Canonical, new(EffectReferenceKind.DisplayReferred, 100, header.Encoding.NominalPeak)), false, header.Encoding);
            }

            if (!preserveRepresentations || inputColor is null || !inputColor.Encoding.Equals(header.PixelEncoding)
                || inputColor.Pixels != header.Encoding || !EffectFrameFormatSelector.Same(inputColor, Describe(new(inputColor.Encoding, inputColor.Semantics), false)))
            {
                throw new NotSupportedException("effect-actual-input-description-unavailable");
            }

            return inputColor;
        }

        private IColorFrame ActualInput()
        {
            if (actualInput is null)
            {
                var description = DescribeActualInput();
                actualInput = session.AcquireActual(transaction);
                Record(actualInput, new(description.Encoding, description.Semantics));
            }
            return actualInput;
        }

        public EffectInputDescription DescribeInput()
        {
            Check();
            EffectColorDescription? inherited;
            try
            {
                inherited = Describe(Inherited(), false);
            }
            catch (NotSupportedException) { inherited = null; }
            var interpretation = transaction.CurrentColorState.InputInterpretation.ResolveProjectBasis(transaction.ProjectOutputContext);
            EffectSignalDescription? signal = null;
            if (interpretation.Availability == InputInterpretationAvailability.Available && interpretation.CurrentEncoding is { } encoding
                && interpretation.CurrentSemantics is { } semantics)
            {
                try
                {
                    var resolved = Describe(new(encoding, semantics), false);
                    signal = new(encoding, semantics, resolved.SignalKind);
                }
                catch (NotSupportedException) { signal = null; }
            }
            return new(inherited, transaction.CurrentColorState)
            {
                CurrentSignal = signal
            };
        }

        private IColorFrame Canonical()
        {
            Check();
            if (canonical is null)
            {
                if (NativeRgb)
                {
                    var target = new EffectColorTarget(ColorEncoding.Canonical, new(EffectReferenceKind.DisplayReferred, 100, transaction.Input.Info.Encoding.NominalPeak));
                    canonical = EffectFrameFormatSelector.Same(DescribeActualInput(), Describe(target, false)) ? ActualInput().Retain() : session.ConvertRgb(transaction, ActualInput(), Describe(target, false));
                    if (!descriptions.ContainsKey(canonical.Info.Resource))
                    {
                        Record(canonical, target);
                    }

                    return canonical;
                }
                canonical = transaction.Input.Info.PixelEncoding.IsCanonical ? session.AcquireCanonical(transaction)
                    : session.ExecuteEncoding(transaction, ActualInput(), colorPlans.Resolve(transaction.Definitions,
                        new(inputColor!.Encoding, inputColor.Semantics), false), ColorEncodingDirection.Decode);
                Record(canonical, new(ColorEncoding.Canonical,
                    new(EffectReferenceKind.DisplayReferred, 100, canonical.Info.Encoding.NominalPeak)));
            }
            return canonical;
        }

        public EffectFrameAcquireResult AcquireInput(EffectFrameRequest request)
        {
            Check();
            ArgumentNullException.ThrowIfNull(request);
            if (views >= MaximumInputViews)
            {
                return EffectFrameAcquireResult.Failure(EffectFrameStatus.Busy, "effect-input-view-limit");
            }

            IColorFrame? result = null;
            CachedInput? cached = null;
            try
            {
                var target = request.Representation == EffectFrameRepresentation.Inherited ? Inherited() : request.Target;
                if (NativeRgb)
                {
                    var wanted = request.Representation == EffectFrameRepresentation.Inherited ? DescribeActualInput() : request.Representation == EffectFrameRepresentation.Canonical ?
                        Describe(new(ColorEncoding.Canonical, new(EffectReferenceKind.DisplayReferred, 100, transaction.Input.Info.Encoding.NominalPeak)), false) : Describe(target!, true);
                    cached = inputViews.Find(entry => EffectFrameFormatSelector.Same(entry.Color, wanted));
                    if (cached is not null)
                    {
                        result = cached.Frame.Retain();
                    }
                    else if (EffectFrameFormatSelector.Same(DescribeActualInput(), wanted))
                    {
                        result = ActualInput().Retain();
                    }
                    else
                    {
                        ReleaseUnusedInputViews();
                        result = session.ConvertRgb(transaction, ActualInput(), wanted);
                        Record(result, new(wanted.Encoding, wanted.Semantics));
                        cached = new(result.Retain(), wanted);
                        inputViews.Add(cached);
                    }
                    var nativeColor = DescribeFrame(result);
                    Check();
                    views++;
                    if (cached is not null)
                    {
                        cached.Users++;
                    }

                    var nativeView = new View(this, result, nativeColor, cached);
                    result = null;
                    return EffectFrameAcquireResult.Success(nativeView);
                }
                if (request.Representation == EffectFrameRepresentation.Canonical || target?.Encoding.IsCanonical == true)
                {
                    result = Canonical().Retain();
                }
                else
                {
                    var description = Describe(target!, true);
                    cached = inputViews.Find(entry => EffectFrameFormatSelector.Same(entry.Color, description));
                    if (cached is not null)
                    {
                        result = cached.Frame.Retain();
                    }
                    else if (preserveRepresentations && EffectFrameFormatSelector.Same(DescribeActualInput(), description))
                    {
                        result = ActualInput().Retain();
                    }
                    else
                    {
                        // 別の表現用に GPU スロットを要求する前に、キャッシュにある未使用の保持分を返す。
                        // 利用側が既に取得した借用は引き続き有効。
                        ReleaseUnusedInputViews();
                        if (preserveRepresentations && !transaction.Input.Info.PixelEncoding.IsCanonical)
                        {
                            result = ConvertFrame(ActualInput(), target!);
                        }
                        else
                        {
                            var plan = colorPlans.Resolve(transaction.Definitions, target!, true);
                            result = session.ExecuteEncoding(transaction, Canonical(), plan, ColorEncodingDirection.Encode);
                            Record(result, target!);
                        }
                        cached = new(result.Retain(), description);
                        inputViews.Add(cached);
                    }
                }
                var color = DescribeFrame(result);
                Check();
                views++;
                if (cached is not null)
                {
                    cached.Users++;
                }

                var view = new View(this, result, color, cached);
                result = null;
                return EffectFrameAcquireResult.Success(view);
            }
            catch (NotSupportedException error)
            {
                return EffectFrameAcquireResult.Failure(request.Representation == EffectFrameRepresentation.Inherited ? EffectFrameStatus.Unavailable : EffectFrameStatus.Unsupported, error.Message);
            }
            catch (EffectFrameBusyException error)
            {
                return EffectFrameAcquireResult.Failure(EffectFrameStatus.Busy, error.Message);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception error)
            {
                faulted = true;
                return EffectFrameAcquireResult.Failure(EffectFrameStatus.Faulted, error.Message);
            }
            finally { result?.Dispose(); }
        }

        private EffectColorDescription DescribeFrame(IColorFrame frame)
        {
            session.ValidateFrame(transaction, frame);
            var h = frame.Info;
            if (!descriptions.TryGetValue(h.Resource, out var description) || !description.Encoding.Equals(h.PixelEncoding)
                || description.Pixels != h.Encoding)
            {
                throw new InvalidOperationException("Effect frame has no matching issued color description.");
            }

            return description;
        }

        private void ReleaseUnusedInputViews()
        {
            var errors = new List<Exception>();
            foreach (var entry in inputViews.Where(entry => entry.Users == 0).ToArray())
            {
                inputViews.Remove(entry);
                Return(entry.Frame, errors);
            }
            if (errors.Count != 0)
            {
                Throw(errors);
            }
        }

        private void Record(IColorFrame frame, EffectColorTarget target)
        {
            session.ValidateFrame(transaction, frame);
            var description = Describe(target, false, frame.Info.Encoding);
            var expected = Describe(target, false);
            if (!target.Encoding.Equals(frame.Info.PixelEncoding) || expected.Pixels != frame.Info.Encoding)
            {
                throw new InvalidOperationException("Effect frame differs from the resolved numerical color description.");
            }

            descriptions.Add(frame.Info.Resource, description);
        }

        public IColorFrame ConvertFrame(IColorFrame input, EffectColorTarget target)
        {
            Check();
            var actual = DescribeFrame(input);
            if (NativeRgb)
            {
                var wanted = Describe(target, true);
                if (EffectFrameFormatSelector.Same(actual, wanted))
                {
                    return input.Retain();
                }

                var convertedRgb = session.ConvertRgb(transaction, input, wanted);
                try
                {
                    Record(convertedRgb, target);
                    return convertedRgb;
                }
                catch { convertedRgb.Dispose(); throw; }
            }
            var plan = colorPlans.Resolve(transaction.Definitions, target, !target.Encoding.IsCanonical);
            if (actual.Encoding.Equals(target.Encoding))
            {
                var expected = Describe(target, false);
                if (actual.Pixels == expected.Pixels && SameSemantics(actual.Semantics, target.Semantics))
                {
                    return input.Retain();
                }

                IColorFrame? copy = null;
                try
                {
                    copy = session.CreateEffectGraph(transaction, input, expected, image => image.QueryInterface<ID2D1Image>());
                    Record(copy, target);
                    return copy;
                }
                catch (Exception error)
                {
                    faulted = true;
                    var failures = new List<Exception> { error };
                    Return(copy, failures);
                    Throw(failures);
                }
            }
            IColorFrame? linear = null, converted = null;
            var errors = new List<Exception>();
            try
            {
                ReleaseUnusedInputViews();
                if (!actual.Encoding.IsCanonical && !target.Encoding.IsCanonical
                    && session.TryExecuteConversion(transaction, input, colorPlans.Resolve(transaction.Definitions,
                        new(actual.Encoding, actual.Semantics), false), plan, out converted))
                {
                    Record(converted!, target);
                    return converted!;
                }
                linear = actual.Encoding.IsCanonical ? input.Retain() : session.ExecuteEncoding(transaction, input,
                    colorPlans.Resolve(transaction.Definitions, new(actual.Encoding, actual.Semantics), false), ColorEncodingDirection.Decode);
                if (target.Encoding.IsCanonical)
                {
                    Record(linear, new(ColorEncoding.Canonical, new(EffectReferenceKind.DisplayReferred, 100, linear.Info.Encoding.NominalPeak)));
                    converted = linear;
                    linear = null;
                }
                else
                {
                    converted = session.ExecuteEncoding(transaction, linear, plan, ColorEncodingDirection.Encode);
                    Record(converted, target);
                }
            }
            catch (Exception error) { faulted = true; errors.Add(error); }
            Return(linear, errors);
            if (errors.Count != 0)
            {
                faulted = true;
                Return(converted, errors);
                Throw(errors);
            }
            return converted!;
        }

        private static bool SameSemantics(ManagedEffectProcessingSemantics left, ManagedEffectProcessingSemantics right)
            => left.ReferenceKind == right.ReferenceKind && left.ReferenceWhiteNits == right.ReferenceWhiteNits && left.NominalPeakNits == right.NominalPeakNits;

        public VideoEffectOutput PassThrough()
        {
            Check();
            var frame = (preserveRepresentations ? ActualInput() : Canonical()).Retain();
            try
            {
                return new(this, frame, DescribeFrame(frame), EffectOutputIntent.PreserveInherited, EffectContentChange.Modified, null, true);
            }
            catch { frame.Dispose(); throw; }
        }

        public VideoEffectOutput CreateOutput(IColorFrame output, EffectOutputIntent intent,
            EffectContentChange change = EffectContentChange.Modified, string? mappingId = null)
        {
            ArgumentNullException.ThrowIfNull(output);
            try
            {
                Check();
                ArgumentNullException.ThrowIfNull(intent);
                if (!Enum.IsDefined(change))
                {
                    throw new ArgumentOutOfRangeException(nameof(change));
                }

                if (change == EffectContentChange.ColorConverted)
                {
                    ArgumentException.ThrowIfNullOrWhiteSpace(mappingId);
                }

                var actual = DescribeFrame(output);
                // ネイティブ評価のスロットを消費する前に、後続処理が要求する表現を解決する。
                _ = ResolveIntent(intent, actual);
                Check();
                return new(this, output, actual, intent, change, mappingId, false);
            }
            catch { output.Dispose(); throw; }
        }

        internal VideoEffectOutput CreateRgbProcessingOutput(EffectFrameFormatSelection selection, IColorFrame output,
            EffectOutputReference reference, IColorFrame? reinterpretedInput, IReadOnlyList<EffectOutputMapping> mappings)
        {
            ArgumentNullException.ThrowIfNull(output);
            EffectColorTarget? reinterpretation = null;
            EffectOutputMapping[] recorded;
            try
            {
                Check();
                if (!NativeRgb)
                {
                    throw new NotSupportedException("native-rgb-effect-access-required");
                }

                ArgumentNullException.ThrowIfNull(reference);
                ArgumentNullException.ThrowIfNull(mappings);
                if (mappings.Count > 16)
                {
                    throw new ArgumentOutOfRangeException(nameof(mappings));
                }

                recorded = mappings.Take(17).ToArray();
                if (recorded.Length > 16 || recorded.Any(entry => entry is null))
                {
                    throw new ArgumentException("Invalid RGB output mappings.", nameof(mappings));
                }

                if (reinterpretedInput is not null)
                {
                    if (reinterpretedInputs?.ContainsKey(reinterpretedInput.Info.Resource) != true)
                    {
                        throw new InvalidOperationException("Input reinterpretation was not issued in this Update.");
                    }

                    var meaning = DescribeFrame(reinterpretedInput);
                    reinterpretation = new(meaning.Encoding, meaning.Semantics);
                }
            }
            catch { output.Dispose(); throw; }
            return CreateRgbProcessingCandidate(selection, output, reference, reinterpretation, recorded);
        }

        private VideoEffectOutput CreateRgbProcessingCandidate(EffectFrameFormatSelection selection, IColorFrame output,
            EffectOutputReference reference, EffectColorTarget? reinterpretation, IReadOnlyList<EffectOutputMapping> mappings)
        {
            var candidate = CreateOutput(selection, output, EffectOutputIntent.UseOutputEncoding);
            candidate.ConversionReference = reference;
            candidate.RgbProcessing = (reinterpretation, mappings);
            return candidate;
        }

        private EffectColorDescription ResolveIntent(EffectOutputIntent intent, EffectColorDescription actual)
        {
            var target = intent.Representation switch
            {
                EffectOutputRepresentation.PreserveInherited => Inherited(),
                EffectOutputRepresentation.UseOutputEncoding => new(actual.Encoding, actual.Semantics),
                EffectOutputRepresentation.Explicit => intent.Target!,
                _ => throw new ArgumentOutOfRangeException(nameof(intent))
            };
            return Describe(target, true);
        }

        internal ManagedEffectResult Normalize(VideoEffectOutput candidate, bool canonicalize)
        {
            ArgumentNullException.ThrowIfNull(candidate);
            IColorFrame? result = null;
            ManagedEffectResult? accepted = null;
            var errors = new List<Exception>();
            try
            {
                Check();
                if (!canonicalize && !preserveRepresentations)
                {
                    throw new InvalidOperationException("Arbitrary output acceptance was not enabled by Host.");
                }

                if (normalized || !ReferenceEquals(candidate.Issuer, this))
                {
                    throw new InvalidOperationException("Foreign or repeated color frame result.");
                }

                if ((adoptedPointOutput is not null || pointChain is { Request.HasPending: true })
                    && !ReferenceEquals(adoptedPointOutput?.Output, candidate))
                {
                    throw new InvalidOperationException("rgb-chain-point-output-not-returned");
                }

                normalized = true;
                var actual = DescribeFrame(candidate.Output);
                if (!actual.Encoding.Equals(candidate.Actual.Encoding) || actual.Pixels != candidate.Actual.Pixels)
                {
                    throw new InvalidOperationException("Color frame candidate changed.");
                }

                var target = ResolveIntent(candidate.Intent, actual);
                result = NativeRgb && canonicalize ? session.ToLegacyCanonical(transaction, candidate.Output) : !canonicalize ? session.RetainValidatedRepresentation(transaction, candidate.Output)
                    : candidate.IsPassThrough ? Canonical().Retain() : actual.Encoding.IsCanonical
                    ? session.ValidateCanonical(transaction, candidate.Output)
                    : session.ExecuteEncoding(transaction, candidate.Output,
                        colorPlans.Resolve(transaction.Definitions, new(actual.Encoding, actual.Semantics), false), ColorEncodingDirection.Decode);
                var previous = transaction.CurrentColorState;
                var color = previous;
                if (adoptedPointOutput is { } point)
                {
                    color = point.Color;
                }
                else if (candidate.ConversionReference is { } reference)
                {
                    color = candidate.RgbProcessing is { } processing
                        ? FromRgbProcessing(previous, target, reference, transaction.ProjectOutputContext, processing.ReinterpretedInput, processing.Mappings)
                        : FromColorConversion(previous, target, reference, transaction.ProjectOutputContext);
                }
                else if (!candidate.IsPassThrough)
                {
                    var content = previous.Content;
                    var history = previous.MappingHistory;
                    var converted = candidate.Change == EffectContentChange.ColorConverted;
                    var id = candidate.MappingId;
                    if (converted)
                    {
                        history = new(history.MappingIds.Append(id!), history.Fingerprint + "/" + id);
                    }

                    var luminance = converted ? new ManagedEffectContentLuminance(target.Semantics.ReferenceWhiteNits, target.Semantics.NominalPeakNits)
                        : content.Luminance is { } old ? new ManagedEffectContentLuminance(old.ReferenceWhiteNits, old.NominalPeakNits) : null;
                    var nextContent = new ManagedEffectContentState(content.Fingerprint + "/effect/" + transaction.Effect.ProcessorId + ":" + transaction.Effect.OperationGeneration,
                        converted ? target.Encoding : content.Encoding, false, checked(content.Generation + 1), luminance);
                    var effectWhite = candidate.Intent.Representation == EffectOutputRepresentation.PreserveInherited
                        ? previous.InputInterpretation.EffectSdrWhiteNits
                        : target.SignalKind == EffectSignalKind.Sdr ? target.Semantics.ReferenceWhiteNits : (double?)null;
                    var interpretation = previous.InputInterpretation
                        .WithEffectOutputBasis(target.Encoding, target.Semantics, effectWhite).MarkModified().WithoutSourcePeak();
                    if (candidate.Output.Info.IccColor is not null)
                    {
                        interpretation = interpretation.WithReferencePeak(target.Semantics.ReferenceWhiteNits, ManagedInputBasisOrigin.EffectOutput);
                    }

                    color = new(target.Encoding, nextContent, history, transaction.Effect.ContextGeneration, target.Semantics, interpretation);
                }
                Check();
                accepted = new ManagedEffectResult(result, color, transaction.DrawResult);
                result = null;
            }
            catch (Exception error) { errors.Add(error); }
            Return(result, errors);
            Return(candidate, errors);
            if (errors.Count != 0)
            {
                Return(accepted, errors);
                Throw(errors);
            }
            return accepted!;
        }

        internal static EffectColorState FromColorConversion(EffectColorState previous, EffectColorDescription actual,
            EffectOutputReference reference, ManagedEffectProjectColorContext? project)
        {
            // 表現だけを変換したため、ソース由来の輝度と確定済みの処理履歴を引き継ぐ。
            var interpretation = previous.InputInterpretation.ResolveProjectBasis(project)
                .WithEffectOutputBasis(actual.Encoding, actual.Semantics, reference.SdrWhiteNits)
                .WithReferencePeak(reference.PeakNits, ManagedInputBasisOrigin.EffectOutput);
            return new(actual.Encoding, previous.Content, previous.MappingHistory, previous.ContextGeneration,
                actual.Semantics, interpretation);
        }

        internal static EffectColorState FromRgbProcessing(EffectColorState previous, EffectColorDescription actual,
            EffectOutputReference reference, ManagedEffectProjectColorContext? project, EffectColorTarget? reinterpretedInput,
            IReadOnlyList<EffectOutputMapping> mappings)
        {
            var interpretation = previous.InputInterpretation.ResolveProjectBasis(project);
            var content = previous.Content;
            var history = previous.MappingHistory;
            if (reinterpretedInput is { } input)
            {
                interpretation = interpretation.Reinterpret(input.Encoding, input.Semantics);
                content = new(content.Fingerprint + "/source-reinterpret", input.Encoding, false, checked(content.Generation + 1),
                    new(input.Semantics.ReferenceWhiteNits, input.Semantics.NominalPeakNits));
            }
            foreach (var mapping in mappings)
            {
                interpretation = interpretation.MarkModified();
                if (!mapping.SourcePeakStillApplies)
                {
                    interpretation = interpretation.WithoutSourcePeak();
                }

                var luminance = mapping.ContentLuminance ?? (content.Luminance is { } old
                    ? new ManagedEffectContentLuminance(old.ReferenceWhiteNits, old.NominalPeakNits)
                    : null);
                content = new(content.Fingerprint + "/" + mapping.Id, ColorEncoding.Canonical, false, checked(content.Generation + 1), luminance);
                history = new([.. history.MappingIds, mapping.Id], history.Fingerprint + "/" + mapping.Id);
            }
            interpretation = interpretation.WithEffectOutputBasis(actual.Encoding, actual.Semantics, reference.SdrWhiteNits)
                .WithReferencePeak(reference.PeakNits, ManagedInputBasisOrigin.EffectOutput);
            return new(actual.Encoding, content, history, previous.ContextGeneration, actual.Semantics, interpretation);
        }

        private static void Return(IDisposable? value, List<Exception> errors)
        {
            try
            {
                value?.Dispose();
            }
            catch (Exception error) { errors.Add(error); }
        }
        private static void Throw(List<Exception> errors)
        {
            if (errors.Count == 1)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(errors[0]).Throw();
            }

            if (errors[0] is OperationCanceledException cancelled)
            {
                throw new OperationCanceledException("Color frame operation cancelled; cleanup also failed.", new AggregateException(errors), cancelled.CancellationToken);
            }

            throw new AggregateException("Color frame operation and cleanup failed.", errors);
        }

        internal ID2D1Image RetainImage(IEffectFrameView view)
        {
            Check();
            var native = RequireView(view);
            return session.RetainOutputImage(transaction, native.Frame);
        }

        internal IColorFrame ReinterpretFrame(IEffectFrameView view, EffectColorTarget interpretation)
        {
            Check();
            ArgumentNullException.ThrowIfNull(interpretation);
            if (!NativeRgb)
            {
                throw new NotSupportedException("native-rgb-effect-access-required");
            }

            var input = RequireView(view);
            var selected = Describe(interpretation, false);
            if (selected.Pixels.Alpha != input.Color.Pixels.Alpha)
            {
                throw new NotSupportedException("effect-reinterpretation-cannot-change-alpha");
            }

            var frame = session.ReinterpretRgb(transaction, input.Frame, selected);
            try
            {
                Record(frame, interpretation);
                (reinterpretedInputs ??= []).Add(frame.Info.Resource, input.Frame.Info.Resource);
                return frame;
            }
            catch
            {
                frame.Dispose();
                throw;
            }
        }

        internal IColorFrame ProcessRgbMapping(IEffectFrameView view, EffectColorTarget target,
            DirectXRgbMapping choice, IColorFrame? reinterpreted)
        {
            Check();
            if (!NativeRgb)
            {
                throw new NotSupportedException("native-rgb-effect-access-required");
            }

            ArgumentNullException.ThrowIfNull(choice);
            var input = RequireView(view);
            if (reinterpreted is not null &&
                (reinterpretedInputs?.TryGetValue(reinterpreted.Info.Resource, out var source) != true || source != input.Frame.Info.Resource))
            {
                throw new InvalidOperationException("Input reinterpretation was not issued from this frame view in this Update.");
            }

            var output = Describe(target, true);
            var numerical = colorPlans.Resolve(transaction.Definitions, target, true);
            var mapping = session.RgbPrograms.PrepareMapping(choice, numerical.Plan);
            return ConvertMappedRgb(reinterpreted ?? input.Frame, target, output, mapping);
        }

        internal void AttachPointChain(DirectXPublicRgbPointChainParticipant participant, TimelineSourceUsage usage)
        {
            Check();
            if (!NativeRgb || pointChain is not null || participant.RgbPointChain is not { } request)
            {
                throw new InvalidOperationException("rgb-chain-point-update-not-current");
            }

            pointChain = (participant, request, usage);
        }

        internal VideoEffectOutput ProcessPointMapping(IEffectFrameView view, EffectFrameFormatSelection selection,
            DirectXRgbPointMapping choice)
        {
            Check();
            if (!NativeRgb)
            {
                throw new NotSupportedException("native-rgb-effect-access-required");
            }

            ArgumentNullException.ThrowIfNull(choice);
            if (adoptedPointOutput is not null)
            {
                throw new InvalidOperationException("rgb-chain-point-output-already-issued");
            }

            var input = RequireView(view);
            RequireSelection(selection, true);
            var output = Describe(choice.Target, true);
            if (!EffectFrameFormatSelector.Same(output, selection.Actual))
            {
                throw new ArgumentException("The point mapping target differs from the selected output.", nameof(choice));
            }

            var numerical = colorPlans.Resolve(transaction.Definitions, choice.Target, true);
            var mapping = session.RgbPrograms.PrepareMapping(choice.Mapping, numerical.Plan);

            IColorFrame? adopted = null;
            DirectXRgbPointChainPlan? prepared = null;
            if (pointChain is { } link)
            {
                try
                {
                    prepared = DirectXPublicRgbPointChainParticipant.Prepare(choice, transaction, transaction.CurrentColorState,
                        input.Frame.Info, output, session.RgbNumericPolicy, colorPlans, session.RgbPrograms, mapping);
                }
                catch (ArgumentException) { }
                catch (NotSupportedException) { }
                adopted = link.Request.TryExecute(link.Participant, link.Usage, session, transaction, input.Frame, prepared);
            }
            if (adopted is null)
            {
                var converted = ConvertMappedRgb(input.Frame, choice.Target, output, mapping);
                return CreateRgbProcessingCandidate(selection, converted, choice.Reference, null, choice.Mappings);
            }
            try
            {
                Record(adopted, choice.Target);
            }
            catch { adopted.Dispose(); throw; }
            Interlocked.Increment(ref DirectXEffectSession.RgbDispatchesForTests);
            Interlocked.Increment(ref DirectXColorEncodingFrameFactory.RgbConversionsForTests);
            var candidate = CreateRgbProcessingCandidate(selection, adopted, choice.Reference, null, choice.Mappings);
            // 受理対象がこの候補と一致した場合は、現在の入力から計算した色を使う。
            adoptedPointOutput = (candidate, prepared!.OutputColor);
            return candidate;
        }

        private IColorFrame ConvertMappedRgb(IColorFrame input, EffectColorTarget target, EffectColorDescription output,
            RgbMappingShaderSource.PreparedMapping mapping)
        {
            var result = session.ConvertRgb(transaction, input, output, mapping.Source, mapping.Lut?.Data);
            try
            {
                Record(result, target);
                return result;
            }
            catch { result.Dispose(); throw; }
        }

        internal ID2D1Image RetainImage(IColorFrame frame)
        {
            Check();
            session.ValidateFrame(transaction, frame);
            return session.RetainOutputImage(transaction, frame);
        }

        internal IColorFrame DecodeIccInput(IEffectFrameView view)
        {
            Check();
            var input = RequireView(view);
            var profile = input.Frame.Info.IccColor?.Profile
                ?? throw new InvalidOperationException("icc-frame-profile-missing");
            var target = new EffectColorTarget(input.Color.Encoding, input.Color.Semantics);
            return CreateGraph(view, target,
                image => session.CreateIccDecodeGraph(image, profile));
        }

        internal IColorFrame CreateGraph(IEffectFrameView view, EffectColorTarget output, Func<ID2D1Image, ID2D1Image> createGraph)
        {
            Check();
            var input = RequireView(view);
            var description = Describe(output, false);
            IColorFrame? result = null;
            try
            {
                result = session.CreateEffectGraph(transaction, input.Frame, description, createGraph);
                Record(result, output);
                return result;
            }
            catch (Exception error)
            {
                faulted = true;
                var failures = new List<Exception> { error };
                Return(result, failures);
                Throw(failures);
                throw;
            }
        }

        internal VideoEffectOutput AcceptPublication(IEffectFrameView view, FrameLease publication, EffectColorDescription description)
        {
            Check();
            var result = session.CreatePublishedGraph(transaction, RequireView(view).Frame, description, publication);
            try
            {
                descriptions.Add(result.Info.Resource, description);
            }
            catch
            {
                result.Dispose();
                throw;
            }

            return CreateOutput(result, EffectOutputIntent.UseOutputEncoding);
        }

        internal FrameLease BorrowPublicFrame(IColorFrame input, ColorGraphicsSession graphics)
        {
            Check();
            session.ValidateFrame(transaction, input);
            var header = input.Info;
            var space = header.ColorOrNull is { } color ? PublicRgbDescription.TryDescribe(color) : null;
            var storage = header.Transport == ImageTransport.MaterializedSurface ? header.PixelFormat : (PixelFormat?)null;
            var pixels = new PixelImageDescription(header.PixelFormat, header.Encoding.Alpha, header.DrawingBounds,
                header.Transport, header.Precision, storage, 96, 96);
            var image = new FrameImageHold(session.RetainOutputImage(transaction, input), []);
            var id = new ColorUpdateId((ulong)transaction.Effect.ProcessorId, (ulong)transaction.DrawResult.LocalId);
            FrameColor? frameColor = header.IccColor ?? (FrameColor?)FrameLease.AsFrameColor(space);
            return FrameLease.FromFrameColor(graphics, image, pixels, frameColor,
                frameColor is null ? ColorOrigin.Unknown : header.PublishedColorOrigin ?? ColorOrigin.Known, id);
        }

        internal EffectColorDescription DescribePublicationTarget(EffectColorTarget target)
        {
            Check();
            return Describe(target, false);
        }

        internal YMM4ColorManagementPlugin.PluginApi.ColorSpace? DescribePublicTarget(EffectColorTarget target)
        {
            Check();
            var description = Describe(target, false);
            var frozen = description.FrozenColor ?? RgbFrameDescriptionResolver.Freeze(transaction.Definitions,
                description.Encoding, description.Pixels, description.RgbSemantics ??
                throw new NotSupportedException("The effect target is not an RGB color."));
            return PublicRgbDescription.TryDescribe(frozen);
        }

        internal IColorFrame RetainPublicConversion(IEffectFrameView view, FrameLease converted, EffectColorTarget target)
        {
            Check();
            var result = session.CreatePublishedGraph(transaction, RequireView(view).Frame, Describe(target, false), converted);
            try
            {
                Record(result, target);
                return result;
            }
            catch
            {
                result.Dispose();
                throw;
            }
        }

        internal VideoEffectOutput AcceptEmptyPublication(IEffectFrameView view, EffectColorTarget target)
        {
            Check();
            var input = RequireView(view);
            var result = session.CreatePublishedEmptyGraph(transaction, input.Frame, Describe(target, false));
            return RecordPublication(result, target);
        }

        private VideoEffectOutput RecordPublication(IColorFrame result, EffectColorTarget target)
        {
            try
            {
                Record(result, target);
            }
            catch
            {
                result.Dispose();
                throw;
            }

            return CreateOutput(result, EffectOutputIntent.UseOutputEncoding);
        }

        private View RequireView(IEffectFrameView view)
        {
            if (view is not View actual || !ReferenceEquals(actual.Owner, this))
            {
                throw new InvalidOperationException("Foreign effect frame view.");
            }

            session.ValidateFrame(transaction, actual.Frame);
            return actual;
        }

        internal void Close()
        {
            closed = true;
            pointChain = null;
            adoptedPointOutput = null;
            var old = canonical;
            canonical = null;
            var actual = actualInput;
            actualInput = null;
            var errors = new List<Exception>();
            Return(old, errors);
            Return(actual, errors);
            foreach (var entry in inputViews)
            {
                Return(entry.Frame, errors);
            }

            inputViews.Clear();
            if (errors.Count != 0)
            {
                Throw(errors);
            }
        }

        private sealed class View(DirectXColorFrameAccess owner, IColorFrame frame, EffectColorDescription color, CachedInput? cached) : IEffectFrameView
        {
            private IColorFrame? held = frame;
            internal DirectXColorFrameAccess Owner => owner;
            public IColorFrame Frame => Volatile.Read(ref held) ?? throw new ObjectDisposedException(nameof(View));
            public EffectColorDescription Color { get; } = color;
            public void Dispose()
            {
                var previous = Interlocked.Exchange(ref held, null);
                if (previous is not null)
                {
                    try
                    {
                        previous.Dispose();
                    }
                    finally
                    {
                        Interlocked.Decrement(ref owner.views);
                        if (cached is not null)
                        {
                            Interlocked.Decrement(ref cached.Users);
                        }
                    }
                }
            }
        }
    }

    internal sealed class EffectFrameBusyException(string message) : InvalidOperationException(message);
}
