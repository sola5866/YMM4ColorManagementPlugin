using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter.Planning;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter.Observations;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter.ColorSettings;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter.Projection;
using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter.Processing;
using YMM4ColorManagementPlugin.ColorModel.Compilation;
using System.Runtime.ExceptionServices;
using Vortice.Direct2D1;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Player.Video.Effects;
using YMM4ColorManagementPlugin.ColorModel.Mathematics;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.Rendering.DirectX.Transforms;
using YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration;
using YMM4ColorManagementPlugin.Rendering.DirectX.Transforms.Effects;
using TypedColorManagement = YMM4ColorManagementPlugin.Rendering.DirectX.ColorManagement;
using TypedGraphicsSession = YMM4ColorManagementPlugin.Rendering.DirectX.ColorGraphicsSession;

namespace YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter.Processing
{
    // SDK の同期スコープは実際のネイティブ Update の前に開き、呼び出しが終わってから閉じる。
    // 次の Update または入力の切り替えまで、処理器がネイティブ出力と独立した候補を保持する。
    internal sealed class ColorSpaceTransformVideoEffectProcessor : IVideoEffectProcessor, IColorManagedVideoEffectProcessor,
        IStableColorManagedEffectInput, IIccColorFrameParticipant, IVideoEffectPreviewInputSource, IEffectFramePlanningParticipant, IRgbFrameCapability,
        IDirectXRgbPointMappingEffect, IDirectXEffectGraphConversion
    {
        private static readonly RgbFrameCapabilities nativeRgbCapabilities = new(RgbFrameContract.ContractId, [PixelFormat.Rgba32Float], [DrawPrecision.Float32]);
        public RgbFrameCapabilities RgbFrameCapabilities => nativeRgbCapabilities;
        private readonly CstManagedState item;
        public IVideoEffectPreviewInputObserver PreviewInputObserver => item;
        private readonly CstStandardProcessorEndpoint standard;
        private readonly IGraphicsDevicesAndContext graphics;
        private CstManagedState? frozenItem;
        private CstManagedState ExecutionItem => frozenItem ?? item.Freeze();
        private readonly ColorEncodingPlanCache numericCache = new();
        private readonly DirectXRgbMappingPreparation rgbPrograms = new();
        private Scope? active;
        private GraphUpdate? graphUpdate;

        private sealed class GraphPlan(CstManagedState settings, EffectColorState inputColor,
            EffectColorTarget target, EffectOutputReference outputReference, ManagedEffectProjectColorContext project,
            EffectColorTarget? reinterpretInput)
            : DirectXEffectGraphConversionPlan(target, outputReference, reinterpretInput)
        {
            internal CstManagedState Settings { get; } = settings;
            internal EffectColorState InputColor { get; } = inputColor;
            internal ManagedEffectProjectColorContext Project { get; } = project;
        }

        DirectXEffectGraphConversionPlan? IDirectXEffectGraphConversion.PrepareGraphConversion(EffectColorDescription input,
            EffectColorState color, ProjectColorContext context, IColorDefinitionView definitions)
        {
            var settings = item.Freeze();
            if (settings.EnableToneMapping)
            {
                return null;
            }

            try
            {
                var project = ColorSpaceTransformFeature.DescribeProject(context);
                var plan = ColorSpaceTransformPlanner.Resolve(settings, color, project.WorkingEncoding, project.WorkingSemantics, definitions,
                    projectInputWhiteNits: project.InputSdrWhiteNits, projectOutput: project, numericCache: numericCache, receivedRgb: true);
                if (plan.Tone is not null || plan.Lut is not null || plan.Gamut is not null
                    || plan.ColorState.ProcessingSemantics is not { } semantics)
                {
                    return null;
                }

                // 通常経路の ReinterpretFrame と同じ明示入力を使い、現在の画像の画素値はそのまま渡す。
                var reinterpretInput = plan.DecodeSelected is { } selected
                    ? new EffectColorTarget(ColorEncoding.FromProgram(selected), plan.DecodeSemantics
                        ?? throw new NotSupportedException("native-reinterpret-meaning-missing"))
                    : null;
                return new GraphPlan(settings, color, new(plan.ColorState.ProcessingEncoding, semantics), OutputReference(plan),
                    project, reinterpretInput);
            }
            catch (ArgumentException) { return null; }
            catch (NotSupportedException) { return null; }
        }

        IDisposable IDirectXEffectGraphConversion.BeginGraphConversion(DirectXEffectGraphConversionPlan plan, DirectXEffectGraphUpdate update)
        {
            if (active is not null || graphUpdate is not null)
            {
                throw new InvalidOperationException("cst-graph-update-reentry");
            }

            return graphUpdate = new(this, (GraphPlan)plan, update);
        }

        private sealed class GraphUpdate(ColorSpaceTransformVideoEffectProcessor owner,
            GraphPlan plan, DirectXEffectGraphUpdate update) : IDisposable
        {
            internal GraphPlan Plan { get; } = plan;
            internal DirectXEffectGraphUpdate Update { get; } = update;
            public void Dispose() => owner.graphUpdate = null;
        }

        private DrawDescription PublishGraph(EffectDescription description, GraphUpdate update, ID2D1Image input)
        {
            var plan = update.Plan;
            var interpretation = plan.InputColor.InputInterpretation.ResolveProjectBasis(plan.Project);
            _ = plan.Settings.TryResolveTone(description.Usage, out _, out _, out var revision, interpretation,
                observationProject: plan.Project);

            ReleaseOutput();
            var output = update.Update.CreateOutput(input);
            try
            {
                PublishNativeOutput(output);
            }
            catch (Exception primary)
            {
                try
                {
                    output.Dispose();
                }
                catch (Exception cleanup) { throw new AggregateException(primary, cleanup); }
                throw;
            }
            plan.Settings.AcceptTone(null, revision, plan.Project);
            return description.DrawDescription;
        }

        private IColorFrame? heldOutput;
        private bool hasNativeOutput;
        private int disposed;
        public EffectFramePlanningDeclaration? DescribeFormats(EffectFramePlanningContext context)
        {
            var item = ExecutionItem;
            if (Volatile.Read(ref disposed) != 0)
            {
                return null;
            }

            try
            {
                // ここでは値が固定された処理方針だけを解決する。
                // 入力の観測、トーン計画の受理、ネイティブ Update は実際のエフェクト実行で行う。
                var plan = ColorSpaceTransformPlanner.Resolve(item, context.CurrentColorState,
                    context.ProjectProcessingEncoding, context.ProjectProcessingSemantics, context.Definitions,
                    projectInputWhiteNits: context.ProjectInputWhiteNits, projectOutput: context.ProjectOutputContext, numericCache: numericCache, receivedRgb: true, rgbPrograms: rgbPrograms);
                var outputs = plan.ColorState.ProcessingEncoding.IsCanonical ? new EffectFrameFormats(EffectFrameRequest.Canonical)
                    : new EffectFrameFormats(EffectFrameRequest.Explicit(new(plan.ColorState.ProcessingEncoding, plan.ColorState.ProcessingSemantics!)));
                var options = new[] { new EffectFramePlanningOption(EffectFrameRequest.Inherited, outputs) };
                var fingerprint = FormattableString.Invariant($"cst-route-v2|{plan.OutputProgram.DescribePreparation()}|{plan.EncodeCurrent?.DescribePreparation()}|{plan.DecodeSelected?.DescribePreparation()}|{plan.Tone}|{plan.Gamut}|{plan.Lut?.Method}|{plan.Lut?.White}|{plan.ColorState.ProcessingSemantics}");
                return new(fingerprint, options, plan.ColorState, true, inputRepresentationIndependent: true);
            }
            catch (ArgumentException) { return null; }
            catch (NotSupportedException) { return null; }
        }
        public DirectXRgbPointMapping? DescribePointMapping(EffectColorDescription input, EffectColorState color,
            ProjectColorContext context, IColorDefinitionView definitions, TimelineSourceUsage usage)
        {
            var settings = ExecutionItem;
            if (!CanChoosePointMapping(settings) || !IsPointInput(input.Encoding, input.RgbSemantics))
            {
                return null;
            }

            try
            {
                var project = ColorSpaceTransformFeature.DescribeProject(context);
                var plan = ColorSpaceTransformPlanner.Resolve(settings, color, project.WorkingEncoding, project.WorkingSemantics,
                    definitions, projectInputWhiteNits: project.InputSdrWhiteNits, projectOutput: project,
                    numericCache: numericCache, receivedRgb: true, rgbPrograms: rgbPrograms);
                return PointMapping(plan, color);
            }
            catch (ArgumentException) { return null; }
            catch (NotSupportedException) { return null; }
        }

        private bool CanChoosePointMapping(CstManagedState settings)
            => Volatile.Read(ref disposed) == 0 && settings.UseAutomaticInputColor && settings.UseTimelineOutput
                && !settings.AutomaticTone && (!settings.EnableToneMapping
                    || settings.ToneMapping is ColorSpaceTransformToneMappingMode.Mobius or ColorSpaceTransformToneMappingMode.None);

        private static bool IsPointInput(ColorEncoding encoding, RgbColorSemantics? semantics)
            => (encoding.IsCanonical || encoding.Definition?.Scope == DefinitionScope.Catalog)
                && semantics?.Luminance == RgbLuminanceState.Absolute;

        private static DirectXRgbPointMapping? PointMapping(ColorSpaceTransformPlan plan, EffectColorState before)
            => plan.DecodeSelected is null && plan.Lut is null && plan.Mapping is { } mapping
                && plan.ColorState.ProcessingSemantics is { } semantics
                ? new(new(plan.ColorState.ProcessingEncoding, semantics), mapping, OutputReference(plan), DescribeOutputMappings(plan, before))
                : null;

        internal ColorSpaceTransformVideoEffectProcessor(CstManagedState item, IGraphicsDevicesAndContext devices, CstStandardProcessorEndpoint standard)
        {
            ArgumentNullException.ThrowIfNull(item);
            ArgumentNullException.ThrowIfNull(devices);
            this.item = item;
            graphics = devices;
            this.standard = standard ?? throw new ArgumentNullException(nameof(standard));
            standard.SetManagedRoute(true);
            try
            {
                item.AdoptManagedObservation();
            }
            catch (Exception primary)
            {
                // 標準処理器への所有権は生成に成功してから受け取る。
                try
                {
                    standard.SetManagedRoute(false);
                    item.RestoreStandardObservation();
                }
                catch (Exception cleanup) { throw new AggregateException(primary, cleanup); }
                throw;
            }
        }

        public Task Completion => standard.Completion;
        public ID2D1Image Output => standard.Output;

        public IVideoEffectColorUpdate BeginUpdate(VideoEffectColorContext context, IVideoEffectColorFrames frames)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
            ArgumentNullException.ThrowIfNull(context);
            ArgumentNullException.ThrowIfNull(frames);
            if (active is not null)
            {
                throw new InvalidOperationException("cst-managed-update-reentry");
            }

            RequireCurrent(context);
            var project = ColorSpaceTransformFeature.DescribeProject(context.ProjectColor);
            return active = new(this, context, project, frames);
        }

        public void SetInput(ID2D1Image? image)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
            if (active?.Updated == true)
            {
                throw new InvalidOperationException("CST input changed after managed Update.");
            }

            ReleaseOutput();
            standard.SetInput(image);
        }

        public DrawDescription Update(EffectDescription description)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
            var input = standard.GetInput() ?? throw new InvalidOperationException("The standalone CST processor has no input image.");
            if (graphUpdate is { } graph)
            {
                return PublishGraph(description, graph, input);
            }

            if (active is not { } scope)
            {
                throw new InvalidOperationException("cst-managed-scope-required");
            }
            RequireCurrent(scope.Context);
            if (scope.Updated)
            {
                throw new InvalidOperationException("cst-managed-update-repeated");
            }

            scope.Updated = true;
            // 入力の接続を使い続ける更新も、前回の出力を返却して現在の色と画像で計算する。
            ReleaseOutput();
            var project = scope.Project;
            var interpretation = scope.Context.ColorState.InputInterpretation.ResolveProjectBasis(project);
            frozenItem = item.Freeze();
            try
            {
                var plan = ResolvePlan(description, scope, interpretation, out var error, out var revision);
                return ExecuteAndPublish(description, scope, plan, error, revision);
            }
            finally { frozenItem = null; }
        }

        private static void RequireCurrent(VideoEffectColorContext context)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if (!context.IsCurrent)
            {
                throw new InvalidOperationException("effect-color-context-ended-or-stale");
            }
        }

        private ColorSpaceTransformPlan ResolvePlan(EffectDescription description, Scope scope,
            ManagedInputInterpretation interpretation, out string? error, out long revision)
        {
            var item = ExecutionItem;
            // 項目のトーン用ロックを保持した TryResolveTone で評価した自動計画をそのまま使う。
            ColorSpaceTransformPlan? automaticPlan = null;
            var resolved = item.TryResolveTone(description.Usage, out var tone, out error, out revision, interpretation,
                () => (automaticPlan = CreatePlan(scope)).Tone, scope.Project);
            if (!resolved)
            {
                item.RejectTone(error!, revision, observationProject: scope.Project);
                throw new NotSupportedException("cst-configuration-failure:" + error);
            }

            try
            {
                return automaticPlan ?? CreatePlan(scope, tone, useToneOverride: true);
            }
            catch (ArgumentException failure) when (IsToneValidationFailure(failure))
            {
                error = failure.Message;
                item.RejectTone(error, revision, observationProject: scope.Project);
                if (!item.TryGetAcceptedTone(description.Usage, out var previous, scope.Project))
                {
                    throw;
                }

                try
                {
                    return CreatePlan(scope, previous, useToneOverride: true);
                }
                catch (ArgumentException rejected) when (IsToneValidationFailure(rejected))
                {
                    item.RejectTone(rejected.Message, revision, previewRejected: true, observationProject: scope.Project);
                    throw;
                }
            }
        }

        private ColorSpaceTransformPlan CreatePlan(Scope scope,
            MobiusToneMappingPlan? tone = null, bool useToneOverride = false)
            => ColorSpaceTransformPlanner.Resolve(ExecutionItem, scope.Context.ColorState, scope.Project.WorkingEncoding,
                scope.Project.WorkingSemantics, scope.Context.Definitions, tone, useToneOverride,
                projectInputWhiteNits: scope.Project.InputSdrWhiteNits, projectOutput: scope.Project,
                numericCache: numericCache, receivedRgb: true, rgbPrograms: rgbPrograms);

        private static bool IsToneValidationFailure(ArgumentException error)
            => error.Message.StartsWith("cst-mobius-", StringComparison.Ordinal);

        private DrawDescription ExecuteAndPublish(EffectDescription description, Scope scope,
            ColorSpaceTransformPlan plan, string? error, long revision)
        {
            var context = scope.Context;
            IColorFrame? candidate = null;
            VideoEffectOutput? output = null;
            IColorFrame? held = null;
            ID2D1Image? native = null;
            try
            {
                if (!DirectXEffectFrames.SupportsRgbFrames(scope.Frames) || scope.Frames is not IEffectFrameFormatAccess formats)
                {
                    throw new NotSupportedException("cst-rgb-frame-access-required");
                }

                var inputSelection = formats.SelectInput(new(EffectFrameRequest.Inherited));
                var selectedInput = inputSelection.Selection ?? throw new NotSupportedException("cst-input-format-" + inputSelection.Status + ":" + inputSelection.Diagnostic);
                var acquired = formats.AcquireInput(selectedInput);
                if (acquired.Status != EffectFrameStatus.Success)
                {
                    throw new NotSupportedException("cst-frame-acquisition-" + acquired.Status + ":" + acquired.Diagnostic);
                }

                using var view = acquired.View!;
                var outputSelection = formats.SelectOutput(selectedInput, new(EffectFrameRequest.Explicit(new(plan.ColorState.ProcessingEncoding, plan.ColorState.ProcessingSemantics!))));
                var selectedOutput = outputSelection.Selection ?? throw new NotSupportedException("cst-output-format-" + outputSelection.Status + ":" + outputSelection.Diagnostic);
                var actual = selectedOutput.Actual;
                var target = new EffectColorTarget(actual.Encoding, actual.Semantics);
                var mapsContent = plan.Tone is not null || plan.Gamut is not null || plan.Lut is not null;
                using var reinterpreted = plan.DecodeSelected is null ? null : DirectXEffectFrames.ReinterpretFrame(scope.Frames, view,
                    new(ColorEncoding.FromProgram(plan.DecodeSelected), plan.DecodeSemantics
                        ?? throw new NotSupportedException("native-reinterpret-meaning-missing")));
                var iccInput = view.Frame.Info.IccColor;
                using var decoded = iccInput is not null && ExecutionItem.UseAutomaticInputColor
                    ? ((DirectXColorFrameAccess)scope.Frames).DecodeIccInput(view)
                    : null;
                var processingInput = reinterpreted ?? decoded;
                if (iccInput is null && CanChoosePointMapping(ExecutionItem) && IsPointInput(view.Color.Encoding, view.Color.RgbSemantics)
                    && PointMapping(plan, context.ColorState) is { } pointMapping)
                {
                    output = DirectXEffectFrames.ProcessPointMapping(scope.Frames, view, selectedOutput, pointMapping);
                }
                else
                {
                    candidate = TryConvertPublicMapping(scope, view, processingInput ?? view.Frame, target, plan);
                    candidate ??= plan.Mapping is { } mapping
                        ? DirectXEffectFrames.ProcessRgbMapping(scope.Frames, view, target, mapping, processingInput)
                        : scope.Frames.ConvertFrame(processingInput ?? view.Frame, target);
                }
                context.CancellationToken.ThrowIfCancellationRequested();
                if (!context.IsCurrent)
                {
                    throw new InvalidOperationException("cst-transaction-changed-before-publication");
                }

                var draw = description.DrawDescription;
                if (output is null)
                {
                    var outputReference = OutputReference(plan);
                    var mappings = mapsContent ? DescribeOutputMappings(plan, context.ColorState) : [];
                    // 候補の受付が失敗してもフレームの所有権は受付側へ移る。
                    var transferred = candidate!;
                    candidate = null;
                    output = !mapsContent && reinterpreted is null
                        ? DirectXEffectFrames.CreateColorConversionOutput(scope.Frames, selectedOutput, transferred, outputReference)
                        : DirectXEffectFrames.CreateRgbProcessingOutput(scope.Frames, selectedOutput, transferred, outputReference, reinterpreted, mappings);
                }
                held = output.Output.Retain();
                native = DirectXEffectFrames.RetainImage(scope.Frames, output.Output);
                scope.Complete(output);
                output = null;
                heldOutput = held;
                held = null;
                PublishNativeOutput(native);
                native = null;

                if (error is null)
                {
                    ExecutionItem.AcceptTone(plan.Tone, revision, scope.Project);
                }
                else
                {
                    ExecutionItem.RejectTone(error, revision, observationProject: scope.Project);
                }

                return DirectXEffectFrames.AttachUpdate(scope.Context, draw);
            }
            catch (Exception primary)
            {
                foreach (var value in new IDisposable?[] { output, native, held, candidate })
                {
                    try
                    {
                        value?.Dispose();
                    }
                    catch (Exception cleanup) { primary = Combine(primary, cleanup, context.CancellationToken); }
                }
                ExceptionDispatchInfo.Capture(primary).Throw();
                throw;
            }
        }

        private IColorFrame? TryConvertPublicMapping(Scope scope, IEffectFrameView view, IColorFrame input,
            EffectColorTarget target, ColorSpaceTransformPlan plan)
        {
            if (plan.Mapping is null)
            {
                return null;
            }

            if (scope.Frames is not DirectXColorFrameAccess access || !TypedColorManagement.TryGetHost().TryGet(out var host) ||
                !host.TryBind(graphics).TryGet(out var bound))
            {
                return null;
            }

            using (bound)
            {
                if (bound is not TypedGraphicsSession session || !session.TryGetTransforms().TryGet(out var transforms))
                {
                    return null;
                }

                var tone = plan.Lut?.Method switch
                {
                    "Ymm4Hlg" => ToneMapping.Ymm4Hlg,
                    "Ymm4Pq" => ToneMapping.Ymm4Pq,
                    _ => PublicTone(plan.Tone),
                };
                if (tone is null)
                {
                    return null;
                }

                var gamut = plan.Gamut?.Mode switch
                {
                    1 => GamutMapping.RgbClip,
                    2 => GamutMapping.LuminancePreservingSoftCompression(Math.Clamp(plan.Gamut.Start * 100d, 0, 99)),
                    _ => GamutMapping.None,
                };
                using var source = access.BorrowPublicFrame(input, session);
                if (source.Frame.ColorSpace is null || access.DescribePublicTarget(target) is not { } targetSpace)
                {
                    // 公開 SDK で記述できない色は、同じ色定義と LUT を使う定義ベースの変換へ渡す。
                    return null;
                }

                var request = ColorConversionPlan.ForImage(targetSpace, new(tone, gamut));
                var result = transforms.ConvertToColorSpace(source, request,
                    new(plan.Lut?.WhiteNits ?? scope.Project?.InputSdrWhiteNits ?? scope.Project?.SdrWhiteNits,
                        plan.Gamut is { Peak: > 0 } bounded ? (double)bounded.Peak * 100 : null));
                if (!result.TryGet(out var converted))
                {
                    throw new NotSupportedException($"cst-public-mapping:{result.Status}:{result.Detail}");
                }

                using (converted)
                {
                    return access.RetainPublicConversion(view, converted, target);
                }
            }
        }

        private static ToneMapping? PublicTone(MobiusToneMappingPlan? prepared)
            => prepared switch
            {
                null => ToneMapping.None,
                { Mode: 3 } clip => ToneMapping.RgbClip((double)clip.Output * 100),
                { Peak: > 0, Scale: > 0 } mobius => ToneMapping.Mobius((double)mobius.Peak * 100 / mobius.Scale,
                    (double)mobius.Output * 100, (double)mobius.Knee * 100, Math.Log2(mobius.Scale),
                    (1d - mobius.ChannelMix) * 100),
                _ => null,
            };

        private static EffectOutputReference OutputReference(ColorSpaceTransformPlan plan)
            => new(plan.ColorState.InputInterpretation.EffectSdrWhiteNits, plan.ColorState.InputInterpretation.ReferencePeakNits);

        private static EffectOutputMapping[] DescribeOutputMappings(ColorSpaceTransformPlan plan, EffectColorState before)
            => plan.ColorState.MappingHistory.MappingIds.Skip(before.MappingHistory.MappingIds.Count)
                .Select((id, index) => index == 0 && plan.Lut is { } lut
                    ? new EffectOutputMapping(id, sourcePeakStillApplies: false, new(lut.WhiteNits, lut.WhiteNits))
                    : new EffectOutputMapping(id, sourcePeakStillApplies: true))
                .ToArray();

        private static Exception Combine(Exception primary, Exception cleanup, CancellationToken token)
            => primary is OperationCanceledException cancelled && cancelled.CancellationToken == token
                ? new OperationCanceledException("CST cancelled; cleanup also failed.", new AggregateException(primary, cleanup), token)
                : new AggregateException(primary, cleanup);

        private void PublishNativeOutput(ID2D1Image output)
        {
            standard.SetManagedOutput(output);
            hasNativeOutput = true;
        }

        private void ReleaseOutput()
        {
            if (!hasNativeOutput && heldOutput is null)
            {
                return;
            }

            // 片方の破棄に失敗しても二重返却しないよう、両方の参照を先に切り離す。
            var held = heldOutput;
            heldOutput = null;
            hasNativeOutput = false;
            var errors = new List<Exception>();
            try
            {
                standard.ClearManagedOutput();
            }
            catch (Exception error) { errors.Add(error); }
            foreach (var value in new IDisposable?[] { held })
            {
                try
                {
                    value?.Dispose();
                }
                catch (Exception error) { errors.Add(error); }
            }
            if (errors.Count != 0)
            {
                throw new AggregateException("CST native output return failed.", errors);
            }
        }

        public void ClearInput()
        {
            if (active is not null)
            {
                throw new InvalidOperationException("CST managed Update is active.");
            }

            ReleaseOutput();
            standard.ClearInput();
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
            {
                return;
            }

            numericCache.Clear();
            var errors = new List<Exception>();
            foreach (var action in new Action[] { () => active?.Dispose(), ReleaseOutput, standard.Dispose })
            {
                try
                {
                    action();
                }
                catch (Exception error) { errors.Add(error); }
            }
            if (errors.Count != 0)
            {
                throw new AggregateException("CST processor cleanup failed.", errors);
            }
        }

        private sealed class Scope(ColorSpaceTransformVideoEffectProcessor owner, VideoEffectColorContext context,
            ManagedEffectProjectColorContext project, IVideoEffectColorFrames frames) : IVideoEffectColorUpdate
        {
            internal VideoEffectColorContext Context { get; } = context;
            internal ManagedEffectProjectColorContext Project { get; } = project;
            internal IVideoEffectColorFrames Frames { get; } = frames;
            internal bool Updated;
            private VideoEffectOutput? candidate;
            private bool taken, closed;

            internal void Complete(VideoEffectOutput value)
            {
                if (closed || taken || candidate is not null)
                {
                    throw new InvalidOperationException("CST color frame result already completed.");
                }

                candidate = value;
            }

            public VideoEffectOutput TakeOutput()
            {
                ObjectDisposedException.ThrowIf(closed, this);
                RequireCurrent(Context);
                var result = candidate ?? throw new InvalidOperationException("CST color frame result absent or already taken.");
                candidate = null;
                taken = true;
                return result;
            }

            public void Dispose()
            {
                if (closed)
                {
                    return;
                }

                closed = true;
                var errors = new List<Exception>();
                var pending = candidate;
                candidate = null;
                try
                {
                    pending?.Dispose();
                }
                catch (Exception error) { errors.Add(error); }
                if (!taken)
                {
                    try
                    {
                        owner.ReleaseOutput();
                    }
                    catch (Exception error) { errors.Add(error); }
                }
                if (ReferenceEquals(owner.active, this))
                {
                    owner.active = null;
                }

                if (errors.Count != 0)
                {
                    throw new AggregateException("CST color frame scope cleanup failed.", errors);
                }
            }
        }
    }
}
