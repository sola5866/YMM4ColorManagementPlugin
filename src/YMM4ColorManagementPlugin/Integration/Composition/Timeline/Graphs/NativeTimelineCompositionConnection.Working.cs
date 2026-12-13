using YMM4ColorManagementPlugin.Integration.Composition.Timeline.Background;
using YMM4ColorManagementPlugin.Integration.Composition.Timeline.Graphs;
using YMM4ColorManagementPlugin.Integration.Composition.Timeline.RootUpdates;
using YMM4ColorManagementPlugin.Integration.Sources.GeneratedInputs;
using YMM4ColorManagementPlugin.Integration.Sources.TimelineInputs;
using YMM4ColorManagementPlugin.Integration.VideoEffects.Adapters;
using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.Color;
using System.Runtime.CompilerServices;
using System.Numerics;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership;
using YukkuriMovieMaker.Player.Video;
using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.ColorPipeline.Projects;
using YMM4ColorManagementPlugin.ColorPipeline.Frames.State;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Completion;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Direct3D11;
using YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration;

namespace YMM4ColorManagementPlugin.Integration.Composition.Timeline
{
    internal sealed partial class NativeTimelineCompositionConnection
    {
        internal static ProjectTimelineColorSpace? TimelineConfigurationForTests;
        private bool workingConnected;
        internal bool UseWorkingRgbCompositionForTests
        {
            get => workingConnected;
            set
            {
                workingConnected = value;
                host.PolicyScopes.WorkingCompositionConnected = value;
            }
        }
        private readonly ConditionalWeakTable<object, DrawingInputHold> drawingInputs = new();
        private readonly ConditionalWeakTable<object, DrawingInputHold> pendingDrawingInputs = new();
        // 寿命を管理する値だけを強参照で保持し、ネイティブの所有者は ConditionalWeakTable の弱参照キーにする。
        private readonly HashSet<DrawingInputHold> drawingHolds = [];
        private readonly List<IDisposable> failedDrawingReturns = [];
        internal Action<DirectXTransformOutputLease>? BeforeFinalDrawingForTests;
        internal Action<DirectXTransformOutputLease>? BeforeTransitionDrawingForTests;
        internal Action<DirectXTransformOutputLease>? WorkingRootForTests;
        internal Action<FrameStamp>? RootCaptureProbeForTests;
        internal Action<IDisposable>? BeforeDrawingReturnForTests;
        internal Action? BeforeWorkingGraphForTests;
        private void ConfigureWorkingFixture(object native)
        {
            if (TimelineConfigurationForTests is not { } configuration)
            {
                return;
            }

            var member = host.Identities.Get(NativeTimelineRootScopeConnection.ObserveMember(native));
            if (!host.Policies.TryGetProjectOwner(member, out var project) || project is null)
            {
                throw new InvalidOperationException("Working fixture requires actual Project membership");
            }

            var settings = host.Policies.CaptureSaveSnapshot(project).Settings;
            settings.Timeline.ColorSpaceMode = ProjectTimelineColorSettings.ExplicitTimeline;
            settings.Timeline.ExplicitColorSpace = configuration.Clone();
            host.Policies.TryReplaceSettings(member, settings);
        }
        // 不変の変換計画と色記述だけを保持する。フレーム、スコープ、プロバイダーのビュー、ネイティブ資源は保持しない。
        private readonly ColorEncodingPlanCache workingPlans = new();
        private readonly GpuEncodingProgramCache workingPrograms = new();
        private readonly NativeGeneratedInputColors generatedInputColors = new();
        private (ColorEncodingPlan Plan, EffectColorDescription Color) ResolveTimelineColorSpace(NativeTimelineRootScopeConnection.Scope scope)
        {
            return NativeInputPreparation.ResolveTimelineColorSpace(scope.Settings, scope.Definitions, workingPlans);
        }

        // 最初の Draw までに、確定した作業色の復号だけを CPU 上で準備する。
        // キューに渡すのは不変の数値計画だけ。デバイスへの登録と係数設定は Draw が行う。
        private ColorEncodingPlan? lastLinearDecodePlan;
        private static int preparingLinearDecode;
        private void QueueLinearDecode(ColorEncodingPlan plan)
        {
            // 連続した設定変更で未使用のコンパイルを積まない。間に合わない場合も Draw が同じキャッシュを使う。
            if (ReferenceEquals(Volatile.Read(ref lastLinearDecodePlan), plan) ||
                Interlocked.CompareExchange(ref preparingLinearDecode, 1, 0) != 0)
            {
                return;
            }

            if (ThreadPool.UnsafeQueueUserWorkItem(static value =>
            {
                try
                {
                    ColorEncodingDrawing.PreparedProgram.ForLinearDecode(value);
                }
                catch (Exception failure)
                {
                    // 準備失敗はキャッシュされない。実際に描画する場合は通常の経路で再試行してエラーを伝える。
                    System.Diagnostics.Trace.TraceWarning("Linear decode preparation failed: {0}", failure.Message);
                }
                finally { Volatile.Write(ref preparingLinearDecode, 0); }
            }, plan, preferLocal: false))
            {
                Volatile.Write(ref lastLinearDecodePlan, plan);
            }
            else
            {
                Volatile.Write(ref preparingLinearDecode, 0);
            }
        }

        private void PrepareWorkingBackground(TimelineUpdateScope call)
        {
            if (call.Scope.BackgroundColor.A == 0)
            {
                return;
            }

            var scope = call.Scope;
            var c = scope.BackgroundColor;
            using var shader = new TimelineBackgroundShader(scope.Graphics, new Vortice.Mathematics.Color4(c.R / 255f, c.G / 255f, c.B / 255f, c.A / 255f),
                scope.Settings, scope.Definitions);
            using var image = shader.Output;
            using var marker = DirectXCompletionMarker.Acquire(scope.Identity, scope.Context);
            if (marker.Enqueue(scope.Token.Context) != CompositeFrameStatus.Success)
            {
                throw new InvalidOperationException("Background producer rejected");
            }

            var timer = System.Diagnostics.Stopwatch.StartNew();
            while (marker.Poll(scope.Token.Context) == CompositeFrameStatus.Busy)
            {
                if (timer.Elapsed > TimeSpan.FromSeconds(10))
                {
                    throw new TimeoutException("Background producer");
                }

                Thread.Yield();
            }
            var canonical = new EffectColorDescription(ColorEncoding.Canonical,
                new(ColorPrimaries.Bt2020, ColorTransfer.Linear, ColorMatrix.IdentityRgb, ColorRange.FloatUnbounded, 100, 10000, 100, AlphaMode.Premultiplied, true, true, false),
                new(EffectReferenceKind.DisplayReferred, 100, 10000), EffectSignalKind.Other)
            {
                RgbSemantics = new(EffectReferenceKind.DisplayReferred, RgbLuminanceState.Absolute, true)
            };
            var frame = scope.Token.Frame;
            using var source = NativeComposedRootFrame.Acquire(host.Frames, scope.Source, scope.Token, scope.Identity, scope.Context,
                new(host.Generation, frame.Generation, host.Generation, scope.Identity.Stamp.DeviceGeneration, "working-background-source", 1), image, image, [], marker, working: canonical, workingDefinitions: scope.Definitions.View);
            var slot = CreateSlot(call, ColorEncodingDirection.Encode);
            var effect = new EffectExecutionStamp(host.Identities.Get(scope.Native).LocalId, host.Identities.Get(slot).LocalId,
                host.Identities.Get(scope.ExecutionGraphics).LocalId, frame.Generation, host.Generation, frame.Generation, frame.Generation, frame.Generation, call.ColorContext);
            var color = new EffectColorState(canonical.Encoding, new("background", canonical.Encoding, false, 0), new([], "background"), call.ColorContext, canonical.Semantics);
            var output = NativeSourceInputExecution.AdaptRgb(host.Frames, scope.Source, scope.Token, source, scope.Context, effect, color, scope.Definitions, slot, working: call.Working, plans: workingPlans, programs: workingPrograms);
            call.OwnGraphDependency(output);
            host.Frames.StageManagedRetained(scope.Source, scope.Token, (ITransformOutputLease)output.Retain(), output.Use);
            call.WorkingBackground = output;
        }
        private bool FillWorkingBackground(ID2D1DeviceContext context, Vortice.RawRectF rectangle, System.Windows.Media.Color color, object native)
        {
            if (current.Value is not { Working: not null } call)
            {
                return false;
            }

            var scope = call.Scope;
            scope.RequireCurrent();
            if (!ReferenceEquals(scope.Native, native) || scope.NativeContext.NativePointer != context.NativePointer || color != scope.BackgroundColor || call.WorkingBackground is not { } background)
            {
                throw new InvalidOperationException("Working background differs from its frozen native frame");
            }

            using var image = background.RetainNativeImage(scope.Context);
            using var brush = context.CreateImageBrush(image, new ImageBrushProperties { SourceRectangle = new(0, 0, 1, 1), ExtendModeX = ExtendMode.Clamp, ExtendModeY = ExtendMode.Clamp, InterpolationMode = InterpolationMode.NearestNeighbor });
            context.FillRectangle(rectangle, brush);
            if (!call.WorkingInputs.Contains(background))
            {
                call.WorkingInputs.Add(background);
            }

            return true;
        }
        private static readonly System.Reflection.FieldInfo framebufferFlood = typeof(YukkuriMovieMaker.Project.Project).Assembly.GetType("YukkuriMovieMaker.Player.Video.Items.FrameBufferSource", true)!
            .GetField("floodEffect", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        private static readonly System.Reflection.FieldInfo framebufferComposite = framebufferFlood.DeclaringType!
            .GetField("compositeEffect", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        private void SetWorkingFrameBufferBlack(TimelineUpdateScope call, object native)
        {
            var flood = (Vortice.Direct2D1.Effects.Flood)framebufferFlood.GetValue(native)!;
            var composite = (Vortice.Direct2D1.Effects.Composite)framebufferComposite.GetValue(native)!;
            using var input = flood.Output;
            var black = flood.Color.W == 0 ? default : call.WorkingBlack;
            if (black == default)
            {
                composite.SetInput(0, input, true);
                return;
            }
            var material = new Vortice.Direct2D1.Effects.ColorMatrix(call.Scope.NativeContext)
            {
                AlphaMode = ColorMatrixAlphaMode.Premultiplied,
                Matrix = new Vortice.Mathematics.Matrix5x4 { M44 = 1, M51 = black.X, M52 = black.Y, M53 = black.Z }
            };
            call.OwnGraphDependency(material);
            material.SetValue((int)ColorMatrixProperties.ClampOutput, false);
            material.SetValue((int)Vortice.Direct2D1.Property.Precision, BufferPrecision.PerChannel32Float);
            material.SetInput(0, input, true);
            using var output = material.Output;
            composite.SetInput(0, output, true);
        }
        private ID2D1Image BeforeFinalDrawing(object native, ISourceOutput source, ID2D1Image image, bool applyItemTransform)
            => BeforeFinalDrawing(native, source.DrawingEffect, image, applyItemTransform: applyItemTransform);

        private ID2D1Image PrepareIccBoundary(TimelineUpdateScope call, EffectSequenceState active, ID2D1Image image, bool toSrgb)
        {
            if (active.PublicImageInfo is not null || active.Producer?.Info.IccColor is not { } color)
            {
                return image;
            }

            var scope = call.Scope;
            var white = color.Luminance.ReferenceWhiteNits ?? active.Producer.Info.Encoding.ReferenceWhite;
            var luminance = YMM4ColorManagementPlugin.PluginApi.LuminanceDefinition.ReferenceWhite(white);
            var space = toSrgb
                ? YMM4ColorManagementPlugin.PluginApi.ColorSpace.Rgb(YMM4ColorManagementPlugin.PluginApi.RgbGamut.Srgb,
                    YMM4ColorManagementPlugin.PluginApi.TransferFunction.Srgb, luminance)
                : YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Icc.DirectXIccGraph.LinearBt2020(luminance);
            var source = YMM4ColorManagementPlugin.ColorModel.Compilation.PublicSourceColor.Describe(space, AlphaMode.Premultiplied);
            var target = SourceRgbDescriptionResolver.BindPlacement(source, white);
            target = target with { FrozenColor = RgbFrameDescriptionResolver.Freeze(
                SourceRgbDescriptionResolver.View(source), target.Encoding, target.Pixels, target.RgbSemantics!) };
            var converted = active.Producer.DecodeIcc(scope.Context, target, toSrgb, () => CheckOrdinary(active));
            call.Resources.Add(converted);
            host.Frames.StageManagedRetained(scope.Source, scope.Token, (ITransformOutputLease)converted.Retain(), converted.Use);
            var state = active.ColorState;
            active.ColorState = new(target.Encoding, state.Content, state.MappingHistory, state.ContextGeneration, target.Semantics,
                state.InputInterpretation.WithProcessingBasis(target.Encoding, target.Semantics));
            active.Producer = converted;
            active.CurrentFrameColor = target;
            active.PreviousOrdinaryLoop = null;
            var owned = converted.RetainNativeImage(scope.Context);
            call.Resources.Add(owned);
            return owned;
        }

        private ID2D1Image PrepareParentGroupInput(TimelineUpdateScope call, EffectSequenceState active,
            EffectExecutionStamp stamp, ID2D1Image image, OrdinaryEffectProcessorAdapter reader)
        {
            if (!active.StartsParentGroup(active.Next))
            {
                return image;
            }

            CheckOrdinary(active);
            if (active.PublicImageInfo is { } publicImage)
            {
                var target = GetPublicDrawingSpace(call);
                if (active.Graph is { ParentGroupBoundaries: true } && ResolvePublicWorkingPlan(call, active))
                {
                    image = PrepareParentGroupGraphInput(call, active, image, reader);
                }
                else
                {
                    image = ConvertPublicEffectGraph(call, active, target);
                }
                active.PublicImageInfo = publicImage with
                {
                    Color = new YMM4ColorManagementPlugin.PluginApi.RgbFrameColor(target),
                    Origin = YMM4ColorManagementPlugin.PluginApi.Frames.ColorOrigin.Known,
                    ToneOutputPeakNits = null,
                    ReferencePeakNits = call.Working.Semantics.NominalPeakNits
                };
                SetParentGroupWorkingColor(active, call.Working);
                active.Graph!.WorkingProgram = null;
                active.Graph.WorkingStatus = WorkingPlanStatus.Supported;
                return image;
            }

            if (active.Graph is { ParentGroupBoundaries: true })
            {
                return PrepareParentGroupGraphInput(call, active, image, reader);
            }

            var input = image;
            image = PrepareIccBoundary(call, active, image, toSrgb: false);
            var working = call.Working;
            var scope = call.Scope;
            var header = active.Producer.Info;
            if (!header.PixelEncoding.Equals(working.Encoding) || header.Encoding != working.Pixels
                || header.RgbSemantics != working.RgbSemantics || header.PixelFormat != PixelFormat.Rgba32Float
                || header.Precision != DrawPrecision.Float32)
            {
                var slot = AcquireCopySlot(call, active.NativeOwner!);
                var boundary = new EffectExecutionStamp(stamp.EffectId, host.Identities.Get(slot).LocalId, stamp.FactoryId,
                    stamp.SessionId, stamp.HostGeneration, stamp.OperationGeneration, stamp.InputGeneration,
                    stamp.PresentationGeneration, stamp.ContextGeneration);
                var converted = NativeSourceInputExecution.AdaptRgb(host.Frames, scope.Source, scope.Token, active.Producer,
                    scope.Context, boundary, active.ColorState, active.Definitions ?? scope.Definitions, slot,
                    working: working, plans: workingPlans, programs: workingPrograms);
                call.Resources.Add(converted);
                host.Frames.StageManagedRetained(scope.Source, scope.Token, (ITransformOutputLease)converted.Retain(), converted.Use);
                image = converted.RetainNativeImage(scope.Context);
                call.Resources.Add(image);
                active.Producer = converted;
            }
            SetParentGroupWorkingColor(active, working);
            if (ParentGroupBoundaryForTests is { } observe && active.SourceItem is { } item)
            {
                observe(scope.Token.Frame, item, scope.Context, input, image);
            }

            CheckOrdinary(active);
            return image;
        }

        private static void SetParentGroupWorkingColor(EffectSequenceState active, EffectColorDescription working)
        {
            var color = active.ColorState;
            active.CurrentFrameColor = working;
            active.ColorState = new(working.Encoding, color.Content, color.MappingHistory, color.ContextGeneration, working.Semantics,
                color.InputInterpretation.WithoutSourcePeak().WithProcessingBasis(working.Encoding, working.Semantics)
                    .WithReferencePeak(working.Semantics.NominalPeakNits, ManagedInputBasisOrigin.Project));
        }
        private ID2D1Image BeforeFinalDrawing(object native, IVideoEffectProcessor drawing, ID2D1Image image, bool transitionBranch = false, bool applyItemTransform = true)
        {
            if (current.Value is not { Working: not null } call)
            {
                return image;
            }

            var active = call.Ordinary ?? throw new InvalidOperationException("Final drawing has no exact native input callback");
            CheckOrdinary(active);
            if (!ReferenceEquals(active.NativeOwner, native) || active.Next != active.Positions.Length)
            {
                throw new InvalidOperationException("Final drawing escaped its effect sequence");
            }

            if (active.Graph?.StaticParentEffects is not null && StaticParentEffectSnapshotProbeForTests is { } observeDraw)
            {
                observeDraw($"drawing:{call.Scope.IsSelectedItem}:{active.PublicImageInfo is not null}");
            }
            if (active.Empty)
            {
                return PrepareInternalDrawing(call, active, drawing, transitionBranch);
            }

            if (active.PublicImageInfo is { } publicImage)
            {
                if (publicImage.Color is null)
                {
                    throw new NotSupportedException("The color effect did not identify its output color for composition.");
                }

                if (call.Scope.IsSelectedItem)
                {
                    if (publicImage.Color is YMM4ColorManagementPlugin.PluginApi.IccRgbFrameColor icc)
                    {
                        image = ConvertPublicEffectGraph(call, active,
                            YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Icc.DirectXIccGraph.LinearBt2020(icc.Luminance));
                    }
                    return image;
                }

                if (!ResolvePublicWorkingPlan(call, active))
                {
                    ConvertPublicEffectGraph(call, active, GetPublicDrawingSpace(call), preservePublication: true);
                    active.Graph!.WorkingProgram = null;
                    active.Graph.WorkingStatus = WorkingPlanStatus.Supported;
                }

                return PrepareInternalDrawing(call, active, drawing, transitionBranch);
            }

            image = PrepareIccBoundary(call, active, image, toSrgb: false);
            if (call.Scope.IsSelectedItem)
            {
                return image;
            }

            if (active.Graph is not null)
            {
                return PrepareInternalDrawing(call, active, drawing, transitionBranch);
            }

            var scope = call.Scope;
            var frame = scope.Token.Frame;
            // ネイティブ側の真偽値で、最終 Drawing と途中のエフェクト出力を区別する。
            if (applyItemTransform && !transitionBranch && CanUseInternalGraph(call)
                && TryPrepareWorkingNode(call, active, drawing, image, out var node))
            {
                if (!call.WorkingGraphInputs.Any(x => ReferenceEquals(x.Use, active.Producer.Use)))
                {
                    call.OwnGraphDependency((DirectXTransformOutputLease)active.Producer.Retain());
                    call.WorkingGraphInputs.Add(active.Producer);
                }

                call.OwnGraphDependency(node!);
                BeforeWorkingGraphForTests?.Invoke();
                var privateImage = node!.RetainImage();
                DrawingInputHold nodeHold;
                lock (gate)
                {
                    if (!drawingInputs.TryGetValue(drawing, out nodeHold!))
                    {
                        nodeHold = new(this);
                        drawingInputs.Add(drawing, nodeHold);
                        drawingHolds.Add(nodeHold);
                    }
                    pendingDrawingInputs.Remove(native);
                    pendingDrawingInputs.Add(native, nodeHold);
                }
                return nodeHold.PrepareGraph(active.Producer, privateImage, call.RetainGraphResources()!);
            }
            DirectXTransformOutputLease output;
            if (TryRetainWorkingInput(call, active, out var existing))
            {
                output = existing!;
                call.OwnGraphDependency(output);
            }
            else
            {
                var slot = AcquireCopySlot(call, native);
                var effect = new EffectExecutionStamp(host.Identities.Get(native).LocalId, host.Identities.Get(slot).LocalId,
                    host.Identities.Get(scope.ExecutionGraphics).LocalId, frame.Generation, host.Generation, frame.Generation, frame.Generation, frame.Generation, call.ColorContext);
                output = NativeSourceInputExecution.AdaptRgb(host.Frames, scope.Source, scope.Token, active.Producer, scope.Context, effect, active.ColorState,
                    active.Definitions ?? scope.Definitions, slot, working: call.Working, plans: workingPlans, programs: workingPrograms);
                call.OwnGraphDependency(output);
                host.Frames.StageManagedRetained(scope.Source, scope.Token, (ITransformOutputLease)output.Retain(), output.Use);
            }
            if (!call.WorkingInputs.Any(value => ReferenceEquals(value.Use, output.Use)))
            {
                call.WorkingInputs.Add(output);
            }

            BeforeFinalDrawingForTests?.Invoke(output);
            if (transitionBranch)
            {
                BeforeTransitionDrawingForTests?.Invoke(output);
            }

            var owned = output.RetainNativeImage(scope.Context);
            DrawingInputHold hold;
            lock (gate)
            {
                if (!drawingInputs.TryGetValue(drawing, out hold!))
                {
                    hold = new(this);
                    drawingInputs.Add(drawing, hold);
                    drawingHolds.Add(hold);
                }
                pendingDrawingInputs.Remove(native);
                pendingDrawingInputs.Add(native, hold);
            }
            return hold.Prepare(output, owned, call.RetainGraphResources());
        }
        private bool TryPrepareWorkingNode(TimelineUpdateScope call, EffectSequenceState active, IVideoEffectProcessor nativeDrawing, ID2D1Image image, out DirectXWorkingGraphNode? node)
        {
            node = null;
            var scope = call.Scope;
            var h = active.Producer.Info;
            if (active.Producer.IsUpdateGraph || h.Frame != scope.Token.Frame || h.Context != scope.Identity.Stamp
                || h.RgbSemantics is null || h.PixelFormat != PixelFormat.Rgba32Float || h.Precision != DrawPrecision.Float32)
            {
                return false;
            }

            using var actual = active.Producer.RetainNativeImage(scope.Context);
            if (actual.NativePointer != image.NativePointer || !active.Producer.IsIssuedBy(scope.Identity, scope.Context))
            {
                return false;
            }

            var effect = new EffectExecutionStamp(host.Identities.Get(active.NativeOwner!).LocalId, 1, host.Identities.Get(scope.ExecutionGraphics).LocalId,
                h.Frame.Generation, host.Generation, h.Frame.Generation, h.Frame.Generation, h.Frame.Generation, call.ColorContext);
            var prepared = NativeSourceInputExecution.PrepareStockWorkingRgb(h, effect, call.Working!, active.Definitions ?? scope.Definitions, workingPlans, workingPrograms);
            if (prepared?.Program is not { } program || prepared.IsAlias || !ColorEncodingConversionProgram.CanDraw(program))
            {
                return false;
            }

            DrawingInputHold hold;
            lock (gate)
            {
                if (!drawingInputs.TryGetValue(nativeDrawing, out hold!))
                {
                    hold = new(this);
                    drawingInputs.Add(nativeDrawing, hold);
                    drawingHolds.Add(hold);
                }
            }
            node = hold.CreateNode(scope.Identity, scope.Context, program, image);
            return true;
        }
        private bool TryRetainWorkingInput(TimelineUpdateScope call, EffectSequenceState active, out DirectXTransformOutputLease? result)
        {
            var scope = call.Scope;
            return NativeSourceInputExecution.TryRetainWorkingInput(host.Frames, scope.Source, scope.Token, active.Producer,
                scope.Context, call.Working!, scope.Definitions, workingPlans, out result);
        }
        private void FinalDrawingCompleted(object native, bool success)
        {
            DrawingInputHold? hold;
            lock (gate)
            {
                pendingDrawingInputs.TryGetValue(native, out hold);
                pendingDrawingInputs.Remove(native);
            }
            if (hold is null)
            {
                return;
            }

            hold.Complete(success);
        }
        private DrawingInputHold GetDrawingInputHold(object reader)
        {
            lock (gate)
            {
                if (drawingInputs.TryGetValue(reader, out var hold))
                {
                    return hold;
                }

                hold = new(this);
                drawingInputs.Add(reader, hold);
                drawingHolds.Add(hold);
                return hold;
            }
        }

        private void FinalDrawingDisposed(object native)
        {
            DrawingInputHold? hold;
            lock (gate)
            {
                drawingInputs.TryGetValue(native, out hold);
                drawingInputs.Remove(native);
            }
            if (hold is null)
            {
                return;
            }

            hold.Dispose();
            lock (gate)
            {
                drawingHolds.Remove(hold);
            }
        }
        private void CloseDrawingInputs()
        {
            DrawingInputHold[] holds;
            lock (gate)
            {
                holds = drawingHolds.ToArray();
            }

            var errors = new List<Exception>();
            foreach (var hold in holds)
            {
                try
                {
                    hold.Dispose();
                    lock (gate)
                    {
                        drawingHolds.Remove(hold);
                    }
                }
                catch (Exception error) { errors.Add(error); }
            }

            if (errors.Count != 0)
            {
                throw new AggregateException("Final drawing holders did not all return", errors);
            }
        }
        private DirectXTransformOutputLease CaptureWorkingRgb(TimelineUpdateScope call, ID2D1Image graph, object origin,
            bool intermediate = false, EffectColorDescription? readTarget = null, bool queueRoot = false)
        {
            var scope = call.Scope;
            var frame = scope.Token.Frame;
            if (!scope.IsNested && !intermediate && readTarget is null)
            {
                RootCaptureProbeForTests?.Invoke(frame);
            }
            var slot = AcquireCopySlot(call, origin);
            var effect = new EffectExecutionStamp(host.Identities.Get(origin).LocalId, host.Identities.Get(slot).LocalId, host.Identities.Get(scope.ExecutionGraphics).LocalId,
                frame.Generation, host.Generation, frame.Generation, frame.Generation, frame.Generation, call.ColorContext);
            var binding = new BindingStamp(host.Generation, frame.Generation, host.Generation,
                scope.Identity.Stamp.DeviceGeneration, "native-working-composite", 1);
            if (!intermediate && readTarget is null && IsInteractiveRoot(call))
            {
                var observed = NativeComposedRootFrame.ObserveBounds(scope.Token, scope.Context, graph, binding.ProviderId);
                if (FrameRasterGeometry.ExceedsMaximumSize(observed.Value))
                {
                    // プレビューのキャンバス外まで広がるグラフは、見える範囲だけを同じFP32で確定する。
                    // Crop と元の入力は更新のグラフ資源に含め、GPU の利用完了まで保持する。
                    var crop = new Vortice.Direct2D1.Effects.Crop(scope.Context);
                    call.OwnGraphDependency(crop);
                    crop.Rectangle = scope.Canvas.CropRectangle;
                    crop.BorderMode = BorderMode.Soft;
                    crop.SetValue((int)Property.Precision, BufferPrecision.PerChannel32Float);
                    crop.SetInput(0, graph, true);
                    using var visible = crop.Output;
                    var visibleBounds = NativeComposedRootFrame.ObserveBounds(scope.Token, scope.Context, visible, binding.ProviderId);
                    return Capture(visible, visibleBounds);
                }

                return Capture(graph, observed);
            }

            return Capture(graph, null);

            DirectXTransformOutputLease Capture(ID2D1Image input, NativeComposedRootFrame.ObservedBounds? observedBounds) => NativeWorkingRgbSubgraphCopy.ExecuteCaptured(scope.Token,
                () => scope.Inputs.CaptureWorkingGraphForUpdate(input, binding, scope.Canvas,
                    call.Working!, call.WorkingInputs.Select(x => (x.Use, x.Info)).ToArray(), scope.Definitions.View, intermediate, ownedStorage: call.RetainGraphResources(),
                    graphInputs: call.WorkingGraphInputs.Select(x => (x.Use, x.Info)).ToArray(), observedBounds: observedBounds),
                captured => NativeWorkingRgbSubgraphCopy.Execute(host.Frames, scope.Source, scope.Token, scope.Identity, scope.Context, captured, input,
                    slot, scope.Definitions, effect, scope.RequireCurrent, readTarget, workingPlans, workingPrograms, queueRoot));
        }
        // YMM4 の通常のルート更新と、外部から明示的に要求された読取りや書き出しを区別する。
        private bool IsInteractiveRoot(TimelineUpdateScope call) =>
            !call.Scope.IsNested && GetRequestedSource(call.Scope.Native) is null &&
            call.Scope.Token.Frame.Domain == ExecutionDomain.Preview;

        private void PublishWorking(TimelineUpdateScope call, ID2D1Image graph, DirectXCompletionMarker? producer,
            bool publishNativeGraph, DirectXTransformOutputLease? captured)
        {
            var scope = call.Scope;
            var working = captured ?? RetainWorkingGraph(call, graph, producer!);
            if (captured is null)
            {
                call.Resources.Add(working);
            }

            WorkingRootForTests?.Invoke(working);
            if (scope.IsNested)
            {
                PublishNestedWorking(call, working);
                return;
            }
            YMM4ColorManagementPlugin.ColorPipeline.Effects.EffectProcessingProjection outputColor;
            lock (workingPlans)
            {
                outputColor = YMM4ColorManagementPlugin.ColorPipeline.Effects.EffectProcessingProjection.FromProjectOutput(
                    scope.Settings, scope.Definitions.View, workingPlans);
            }

            var outputRgb = outputColor.Resolved.FreezeActual(outputColor.Semantics.ReferenceKind);
            CompositeFrameInfo Describe(ColorFrameInfo header) => new(header, scope.Token.Usage, scope.Settings.OutputIntentGeneration, scope.Settings.DefaultSdrWhiteNits,
                scope.Settings.DefaultOutputProfile, "native-working-rgb-root", false, null, "unknown", [], scope.Settings.DefaultHdrPeakNits)
            {
                ProjectColor = new(outputColor.Encoding, outputRgb.Pixels),
                ProjectOutput = PublicRgbDescription.TryDescribe(outputRgb) is { } outputSpace
                    ? new(outputSpace, PluginApi.ColorMapping.None, scope.Settings.OutputWhiteNits, scope.Settings.OutputHdrPeakNits)
                    : null,
                ProjectDefinitions = scope.Definitions.View,
                ProcessingGeneration = scope.Settings.Timeline.Generation
            };
            if (publishNativeGraph)
            {
                scope.Inputs.PublishNativeGraph((DirectXTransformOutputLease)working.Retain(), Describe);
            }
            else
            {
                var published = scope.Inputs.PublishAdaptedRoot((DirectXTransformOutputLease)working.Retain(), Describe);
                GetRequestedSource(scope.Native)?.Complete(published, scope.Context);
            }
        }

        private DirectXTransformOutputLease RetainWorkingGraph(TimelineUpdateScope call, ID2D1Image graph,
            DirectXCompletionMarker producer)
        {
            var scope = call.Scope;
            var binding = new BindingStamp(host.Generation, scope.Token.Frame.Generation, host.Generation,
                scope.Identity.Stamp.DeviceGeneration, "native-working-graph", 1);
            var observed = NativeComposedRootFrame.ObserveBounds(scope.Token, scope.Context, graph, binding.ProviderId);
            if (call.PublishReaderGraph && FrameRasterGeometry.ExceedsMaximumSize(observed.Value))
            {
                // 表示できるキャンバスに収める。ここでは Crop グラフだけを作り、表示パスまで評価しない。
                var crop = new Vortice.Direct2D1.Effects.Crop(scope.Context);
                call.OwnGraphDependency(crop);
                crop.Rectangle = scope.Canvas.CropRectangle;
                crop.BorderMode = BorderMode.Soft;
                crop.SetValue((int)Property.Precision, BufferPrecision.PerChannel32Float);
                crop.SetInput(0, graph, true);
                using var visible = crop.Output;
                return Retain(visible, NativeComposedRootFrame.ObserveBounds(scope.Token, scope.Context, visible, binding.ProviderId));
            }

            return Retain(graph, observed);

            DirectXTransformOutputLease Retain(ID2D1Image image, NativeComposedRootFrame.ObservedBounds bounds)
                => scope.Inputs.CaptureWorkingGraph(image, binding, producer, scope.Canvas, call.Working,
                    call.WorkingInputs.Select(x => (x.Use, x.Info)).ToArray(), scope.Definitions.View,
                    ownedStorage: call.RetainGraphResources(), graphInputs: call.WorkingGraphInputs.Select(x => (x.Use, x.Info)).ToArray(),
                    observedBounds: bounds);
        }
        private void PublishNestedWorking(TimelineUpdateScope call, DirectXTransformOutputLease working)
        {
            var parent = call.Parent ?? throw new InvalidOperationException("Working child has no parent");
            parent.Resources.Add(working);
            call.Resources.Remove(working);
            parent.Scene!.AcceptChild(call.Scope.Native, working, ManagedInputInterpretation.Merge(call.InputInterpretations.Values));
            AfterNestedCopyForTests?.Invoke(call.Scope, working);
        }
        private sealed class DrawingInputHold(NativeTimelineCompositionConnection owner) : IDisposable
        {
            private readonly object sync = new(); private IColorFrame? lease, pendingLease; private ID2D1Image? image, pendingImage;
            private NativeWorkingGraphResources? dependencies, pendingDependencies;
            private bool failed, closed, pendingInternal;
            private ColorEncodingDrawing.Registration? registration;
            private ReusableNode? reusableNode;
            private VideoPlacementNode? videoPlacement;

            private sealed record ReusableNode(HostObjectId Key, ExecutionContextStamp Context, nint Input,
                GpuEncodingProgram Program, DirectXWorkingGraphNode Node, FrameSourceHandle? MutationSource);

            private sealed class VideoPlacementNode(FrameSourceHandle source, ExecutionContextStamp context,
                Vortice.Direct2D1.Effects.AffineTransform2D effect, ID2D1Image output) : IDisposable
            {
                internal FrameSourceHandle Source { get; } = source;
                internal ExecutionContextStamp Context { get; } = context;
                internal Vortice.Direct2D1.Effects.AffineTransform2D Effect { get; } = effect;
                internal ID2D1Image Output { get; } = output;
                internal Matrix3x2? Transform { get; set; }

                public void Dispose()
                {
                    try
                    {
                        Output.Dispose();
                    }
                    finally
                    {
                        Effect.Dispose();
                    }
                }
            }

            internal ID2D1Image PrepareVideoPlacementInput(TimelineUpdateScope call, ID2D1Image bitmap, Matrix3x2 transform)
            {
                var scope = call.Scope;
                scope.RequireCurrent();
                if (!CanMutateFixedItemGraph(call))
                {
                    throw new InvalidOperationException("Video placement has no retired item graph authority.");
                }

                lock (sync)
                {
                    if (closed || failed)
                    {
                        throw new InvalidOperationException("Video placement reader is closed or failed.");
                    }

                    if (videoPlacement is not { } placement || !ReferenceEquals(placement.Source, scope.Source)
                        || placement.Context != scope.Identity.Stamp)
                    {
                        Return(videoPlacement);
                        videoPlacement = null;
                        var effect = new Vortice.Direct2D1.Effects.AffineTransform2D(scope.Context);
                        try
                        {
                            effect.BorderMode = BorderMode.Hard;
                            videoPlacement = placement = new(scope.Source, scope.Identity.Stamp, effect, effect.Output);
                        }
                        catch
                        {
                            effect.Dispose();
                            throw;
                        }
                    }

                    call.OwnGraphDependency(placement.Effect.QueryInterface<ID2D1Effect>());
                    if (placement.Transform != transform)
                    {
                        placement.Effect.TransformMatrix = transform;
                        placement.Transform = transform;
                    }

                    placement.Effect.SetInput(0, bitmap, true);
                    return placement.Output.QueryInterface<ID2D1Image>();
                }
            }

            internal DirectXWorkingGraphNode? TryReuseNode(DirectXFrameIdentityOwner identity, ID2D1DeviceContext context,
                GpuEncodingProgram program, ID2D1Image input, HostObjectId? reuseKey, bool parentBoundary = false,
                FrameSourceHandle? mutationSource = null)
            {
                if (reuseKey is not { } storage)
                {
                    return null;
                }

                lock (sync)
                {
                    if (closed || failed || pendingLease is not null || pendingInternal || reusableNode is not { } cached
                        || cached.Key != storage || cached.Context != identity.Stamp
                        || !ReferenceEquals(cached.MutationSource, mutationSource)
                        || mutationSource is null && cached.Input != input.NativePointer
                        || !ReferenceEquals(cached.Program, program) || !identity.IsCurrent(context))
                    {
                        return null;
                    }

                    if (mutationSource is not null)
                    {
                        cached.Node.ReplaceRetiredInput(identity, context, input);
                    }

                    var retained = cached.Node.Retain();
                    if (!parentBoundary)
                    {
                        Interlocked.Increment(ref owner.StaticWorkingNodeReusesForTests);
                    }

                    return retained;
                }
            }

            internal DirectXWorkingGraphNode CreateNode(DirectXFrameIdentityOwner identity, ID2D1DeviceContext context,
                GpuEncodingProgram program, ID2D1Image input, HostObjectId? reuseKey = null, bool parentBoundary = false,
                FrameSourceHandle? mutationSource = null)
            {
                lock (sync)
                {
                    if (closed || failed || pendingLease is not null || pendingInternal)
                    {
                        throw new InvalidOperationException("Working drawing owner is closed, failed or reentrant");
                    }

                    if (TryReuseNode(identity, context, program, input, reuseKey, parentBoundary, mutationSource) is { } retained)
                    {
                        return retained;
                    }

                    ClearReusableNode();
                    var prepared = ColorEncodingDrawing.PreparedProgram.ForWorking(program);
                    if (registration is null || !registration.MatchesKnownContext(context, identity.Stamp, prepared))
                    {
                        registration?.Close();
                        registration = null;
                        registration = prepared.Register(context, identity.Stamp, workerNeutral: true);
                    }
                    var node = DirectXWorkingGraphNode.Create(identity, context, program, input, registration);
                    if (reuseKey is { } stable)
                    {
                        try
                        {
                            reusableNode = new(stable, identity.Stamp, input.NativePointer, program, node.Retain(), mutationSource);
                        }
                        catch { node.Dispose(); throw; }
                    }
                    return node;
                }
            }
            internal void ClearReusableNode()
            {
                lock (sync)
                {
                    var previous = reusableNode;
                    reusableNode = null;
                    Return(previous?.Node);
                }
            }
            internal ID2D1Image Prepare(DirectXTransformOutputLease output, ID2D1Image owned, NativeWorkingGraphResources? ownedDependencies = null)
            {
                lock (sync)
                {
                    if (output.IsUpdateGraph || closed || failed || pendingLease is not null || pendingInternal)
                    {
                        var errors = new List<Exception> { new InvalidOperationException("Final drawing input is closed, failed or reentrant") };
                        foreach (var value in new IDisposable?[] { owned, ownedDependencies })
                        {
                            try
                            {
                                Return(value);
                            }
                            catch (Exception error) { errors.Add(error); }
                        }

                        throw new AggregateException(errors);
                    }
                    pendingImage = owned;
                    pendingDependencies = ownedDependencies;
                    try
                    {
                        ClearReusableNode();
                        pendingLease = output.Retain();
                        if (image is not null && image.NativePointer == owned.NativePointer)
                        {
                            pendingImage = null;
                            Return(owned);
                            return image;
                        }
                        return owned;
                    }
                    catch (Exception primary)
                    {
                        failed = true;
                        var errors = new List<Exception> { primary };
                        foreach (var resource in new IDisposable?[] { pendingLease, pendingImage, pendingDependencies })
                        {
                            try
                            {
                                Return(resource);
                            }
                            catch (Exception error) { errors.Add(error); }
                        }

                        pendingLease = null;
                        pendingImage = null;
                        pendingDependencies = null;
                        if (errors.Count > 1)
                        {
                            throw new AggregateException("Final drawing preparation and return failed", errors);
                        }

                        throw;
                    }
                }
            }
            internal ID2D1Image PrepareGraph(DirectXTransformOutputLease input, ID2D1Image owned, NativeWorkingGraphResources ownedDependencies)
            {
                // 保持するのは完了済みの上流入力。タイムラインカラースペースへの変換後のフレームはまだ確定していない。
                // ノードの評価権限と GPU の使用終了はルートの利用側が管理する。
                return Prepare(input, owned, ownedDependencies);
            }
            internal ID2D1Image PrepareInternal(ID2D1Image owned, NativeWorkingGraphResources ownedDependencies)
            {
                lock (sync)
                {
                    if (closed || failed || pendingLease is not null || pendingInternal)
                    {
                        var errors = new List<Exception> { new InvalidOperationException("Internal Drawing input is unavailable") };
                        foreach (var value in new IDisposable[] { owned, ownedDependencies })
                        {
                            try
                            {
                                Return(value);
                            }
                            catch (Exception e) { errors.Add(e); }
                        }

                        throw new AggregateException(errors);
                    }
                    pendingInternal = true;
                    pendingImage = owned;
                    pendingDependencies = ownedDependencies;
                    if (image is not null && image.NativePointer == owned.NativePointer)
                    {
                        pendingImage = null;
                        Return(owned);
                        return image;
                    }
                    return owned;
                }
            }
            internal void Complete(bool success)
            {
                lock (sync)
                {
                    if (pendingLease is null && !pendingInternal)
                    {
                        return;
                    }

                    if (!success)
                    {
                        failed = true;
                        registration?.Isolate();
                        return;
                    } // どちらのネイティブ入力も、ネイティブの Dispose または中核の処理終了まで保持する。
                    var previous = lease;
                    lease = pendingLease;
                    pendingLease = null;
                    pendingInternal = false;
                    var previousDependencies = dependencies;
                    dependencies = pendingDependencies;
                    pendingDependencies = null;
                    ID2D1Image? previousImage = null;
                    if (pendingImage is not null)
                    {
                        previousImage = image;
                        image = pendingImage;
                        pendingImage = null;
                    }
                    var errors = new List<Exception>();
                    foreach (var resource in new IDisposable?[] { previous, previousImage, previousDependencies })
                    {
                        try
                        {
                            Return(resource);
                        }
                        catch (Exception error) { errors.Add(error); }
                    }

                    if (errors.Count != 0)
                    {
                        throw new AggregateException("Previous drawing inputs did not all return", errors);
                    }
                }
            }
            private void Return(IDisposable? resource)
            {
                if (resource is null)
                {
                    return;
                }

                try
                {
                    owner.BeforeDrawingReturnForTests?.Invoke(resource);
                    resource.Dispose();
                }
                catch { failed = true; registration?.Isolate(); lock (owner.gate) { owner.failedDrawingReturns.Add(resource); } throw; }
            }
            public void Dispose()
            {
                lock (sync)
                {
                    if (closed)
                    {
                        return;
                    }

                    var errors = new List<Exception>();
                    try
                    {
                        ClearReusableNode();
                    }
                    catch (Exception error) { errors.Add(error); }
                    foreach (var resource in new IDisposable?[] { videoPlacement, lease, pendingLease, image, pendingImage, dependencies, pendingDependencies })
                    {
                        try
                        {
                            Return(resource);
                        }
                        catch (Exception error) { errors.Add(error); }
                    }

                    try
                    {
                        registration?.Close();
                        registration = null;
                    }
                    catch (Exception error) { errors.Add(error); }
                    if (errors.Count != 0)
                    {
                        throw new AggregateException("Final drawing input return failed", errors);
                    }

                    lease = pendingLease = null;
                    image = pendingImage = null;
                    dependencies = pendingDependencies = null;
                    videoPlacement = null;
                    closed = true;
                }
            }
        }
    }
}
