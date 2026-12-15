using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.Integration.VideoEffects.Adapters;
using YMM4ColorManagementPlugin.Integration.VideoEffects.Updates;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Icc;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership;
using YukkuriMovieMaker.Player.Video;
using ColorSpace = YMM4ColorManagementPlugin.PluginApi.ColorSpace;
using PublicOutputIntent = YMM4ColorManagementPlugin.PluginApi.FileWriter.ProjectOutputIntent;

namespace YMM4ColorManagementPlugin.Integration.Composition.Timeline
{
    internal sealed partial class NativeTimelineCompositionConnection
    {
        internal long PublicGraphEffectUpdatesForTests, PublicGraphEffectEmptyOutputsForTests;

        private NativeEffectUpdateResult DispatchPublicGraphEffect(OrdinaryProcessorBinding binding, ID2D1Image image,
            EffectDescription description, Func<ID2D1Image, EffectDescription, NativeEffectUpdateResult> native,
            OrdinaryEffectProcessorAdapter reader)
        {
            var call = RequireCall();
            var active = call.Ordinary ?? throw new InvalidOperationException("The color effect has no active source.");
            CheckOrdinary(active);
            if (active.Dispatching || active.Loop is not null || active.Next >= active.Positions.Length)
            {
                throw new InvalidOperationException("The color effect is outside its admitted sequence.");
            }

            active.CurrentStamp = BindEffectProcessor(call, active, binding, reader);
            if (active.Graph?.StaticParentEffects is not null)
            {
                StaticParentEffectSnapshotProbeForTests?.Invoke("public:update");
            }
            if (active.Empty)
            {
                return SkipEffectOnEmpty(active, image, description);
            }

            active.PreviousOrdinaryLoop = null;
            active.Dispatching = true;
            try
            {
                image = PrepareParentGroupInput(call, active, active.CurrentStamp, image, reader);
                if (active.Graph is { } currentGraph && currentGraph.Image.NativePointer != image.NativePointer)
                {
                    throw new InvalidOperationException("The color effect input differs from the preceding graph.");
                }

                var processor = reader.PublicGraphProcessor!;
                var kinds = processor.InputKinds;
                if ((kinds & (ColorInputKinds.NumericRgb | ColorInputKinds.IccRgb)) == ColorInputKinds.NumericRgb)
                {
                    if (active.PublicImageInfo is { Color: IccRgbFrameColor })
                    {
                        image = ConvertPublicGraphForOrdinaryEffect(call, active);
                    }
                    else if (active.PublicImageInfo is null && active.Producer?.Info.IccColor is not null)
                    {
                        image = PrepareIccBoundary(call, active, image, toSrgb: true);
                        if (active.Graph is { } convertedGraph)
                        {
                            convertedGraph.Replace(image);
                        }
                    }
                }

                // 既存の完成済み入力を起点にしても、公開エフェクトの出力はここから遅延グラフでつなぐ。
                if (active.Graph is null)
                {
                    var producer = active.Producer ?? throw new InvalidOperationException("The color effect has no completed input.");
                    var graph = new ItemGraph(image, null);
                    call.Resources.Add(graph);
                    call.OwnGraphDependency((DirectXTransformOutputLease)producer.Retain());
                    active.Graph = graph;
                    call.InternalGraphUsed = true;
                }

                if (active.Graph.StaticEffects is not null)
                {
                    active.Graph.StaticEffects = null;
                    RetireStaticEffectSnapshot(active.NativeOwner!);
                }

                active.CallingNative = true;
                var observe = active.Graph.StaticParentEffects is not null ? new GraphTransformObservation() : null;
                NativeEffectUpdateResult result;
                try
                {
                    result = native(image, description);
                }
                finally
                {
                    observe?.Dispose();
                    active.CallingNative = false;
                }
                CheckOrdinary(active);

                if (result.Color.Kind == ColorOutputKind.Empty)
                {
                    if (active.Graph.StaticParentEffects is not null)
                    {
                        StaticParentEffectSnapshotProbeForTests?.Invoke("public:empty");
                    }
                    InvalidateStaticParentEffects(active);
                    result = result with { Description = result.Description with { Opacity = 0 } };
                    active.Empty = true;
                    active.PublicImageInfo = null;
                    active.CurrentFrameColor = null;
                    active.Graph.WorkingProgram = null;
                    active.Graph.WorkingStatus = WorkingPlanStatus.Supported;
                    var previous = active.ColorState;
                    PublishLiveEffectOutput(active, result, new(previous.ProcessingEncoding, previous.Content, previous.MappingHistory,
                        previous.ContextGeneration, previous.ProcessingSemantics, ManagedInputInterpretation.Unavailable));
                    Interlocked.Increment(ref PublicGraphEffectEmptyOutputsForTests);
                    return result;
                }

                if (result.Color is not { Kind: ColorOutputKind.Image, ImageInfo: { } output })
                {
                    throw new InvalidOperationException("The color effect returned no image metadata.");
                }

                var state = AcceptPublicGraphColor(call, active, active.PublicEffectInput!.Value, output);
                ObserveStaticParentEffect(call, active, image, description.DrawDescription, result, output, observe?.SinglePublication);
                PublishLiveEffectOutput(active, result, state);
                Interlocked.Increment(ref PublicGraphEffectUpdatesForTests);
                return result;
            }
            finally
            {
                active.PublicEffectInput = null;
                active.Dispatching = false;
            }
        }

        private static NativeEffectUpdateResult SkipEffectOnEmpty(EffectSequenceState active, ID2D1Image image, EffectDescription description)
        {
            if (active.Graph!.Image.NativePointer != image.NativePointer)
            {
                throw new InvalidOperationException("The empty output changed before the next effect.");
            }

            active.Next++;
            return new(description.DrawDescription, image, ColorOutputInfo.Empty, Skipped: true);
        }

        private ColorEffectContext GetPublicEffectContext(IColorVideoEffectProcessor processor, ID2D1Image image)
        {
            var call = RequireCall();
            var active = call.Ordinary!;
            var scope = call.Scope;
            CheckOrdinary(active);
            var input = active.PublicImageInfo ?? DescribePublicEffectInput(call, active, image);
            var kind = input.Color switch
            {
                RgbFrameColor => ColorInputKinds.NumericRgb,
                IccRgbFrameColor => ColorInputKinds.IccRgb,
                _ => ColorInputKinds.Unknown
            };
            if ((processor.InputKinds & kind) == 0)
            {
                throw new NotSupportedException($"The color effect does not accept {kind} input.");
            }
            active.PublicEffectInput = input;

            var project = EffectProjectColor.Capture(scope.ProjectEffectColor);
            var working = GetPublicDrawingSpace(call);
            var icc = input.Color as IccRgbFrameColor;
            if (call.PreviewEffectInputs is { } preview
                && (icc is not null || active.CurrentFrameColor?.RgbSemantics is not null)
                && processor is IColorEffectPreviewInputSource { PreviewInputObserver: { } observer })
            {
                preview.Record(observer, new(active.ColorState, project, (active.Definitions ?? scope.Definitions).View, icc));
            }

            var interpretation = active.ColorState.InputInterpretation;
            var projectOutput = project.OutputRgbColor is { } output
                ? PublicRgbDescription.TryDescribe(output)
                : null;
            return new(new(input, GetPublicEffectUpdateId(call, active)), new(working, project.InputSdrWhiteNits),
                new(project.InputSdrWhiteNits))
            {
                ProjectOutput = projectOutput is null ? null : new PublicOutputIntent(projectOutput, ColorMapping.None,
                    project.OutputColor.ReferenceWhiteNits, project.OutputColor.PeakLuminanceNits),
                TimelineHdrTargetPeakNits = project.TimelineHdrTargetPeakNits,
                InputReferencePeakNits = interpretation.ReferencePeakNits ?? interpretation.DeclaredMaxCllNits,
                InputSdrWhiteNits = interpretation.EffectSdrWhiteNits
            };
        }

        private ColorUpdateId GetPublicEffectUpdateId(TimelineUpdateScope call, EffectSequenceState active)
            => new((ulong)host.Identities.Get(active.NativeOwner!).LocalId, (ulong)call.Scope.Token.Frame.UpdateSequence);

        private static ColorSpace GetPublicDrawingSpace(TimelineUpdateScope call)
        {
            var working = call.Working;
            var frozen = working.FrozenColor ?? RgbFrameDescriptionResolver.Freeze(call.Scope.Definitions.View,
                working.Encoding, working.Pixels, working.RgbSemantics!);
            return PublicRgbDescription.TryDescribe(frozen)
                ?? throw new NotSupportedException("The drawing color cannot be represented by the public SDK.");
        }

        private static ColorImageInfo DescribePublicEffectInput(TimelineUpdateScope call, EffectSequenceState active, ID2D1Image image)
        {
            var actual = active.CurrentFrameColor;
            var header = active.Producer?.Info;
            FrameColor? color = header?.IccColor;
            if (color is null && actual is { RgbSemantics: { } semantics })
            {
                var definitions = (active.Definitions ?? call.Scope.Definitions).View;
                var numeric = actual.FrozenColor ?? RgbFrameDescriptionResolver.Freeze(definitions, actual.Encoding, actual.Pixels, semantics);
                if (PublicRgbDescription.TryDescribe(numeric) is { } space)
                {
                    color = new RgbFrameColor(space);
                }
            }

            if (active.Next == 0 && active.GeneratedImageInfo is { } generated)
            {
                return generated with { Color = color ?? generated.Color };
            }

            using var bitmap = image.QueryInterfaceOrNull<ID2D1Bitmap>();
            ColorDpi? dpi = null;
            if (bitmap is not null)
            {
                bitmap.GetDpi(out var x, out var y);
                dpi = new(x, y);
            }

            return new(color, color is null ? ColorOrigin.Unknown : header?.PublishedColorOrigin ?? ColorOrigin.Known,
                actual?.Pixels.Alpha ?? header?.Encoding.Alpha ?? AlphaMode.Premultiplied,
                active.Graph is { CompletedCurrent: false } ? null : header?.Precision, dpi)
            {
                ReferencePeakNits = active.ColorState.InputInterpretation.ReferencePeakNits
            };
        }

        private EffectColorState AcceptPublicGraphColor(TimelineUpdateScope call, EffectSequenceState active, ColorImageInfo input, ColorImageInfo output)
        {
            if (output.Alpha is not (AlphaMode.Premultiplied or AlphaMode.Opaque) || !Enum.IsDefined(output.Origin) ||
                (output.Color is null) != (output.Origin == ColorOrigin.Unknown) ||
                output.Precision is { } precision && !Enum.IsDefined(precision) ||
                output.ToneOutputPeakNits is { } peak && (!double.IsFinite(peak) || peak < 0) ||
                output.ReferencePeakNits is { } reference && (!double.IsFinite(reference) || reference < 0))
            {
                throw new NotSupportedException("The color effect published unsupported graph metadata.");
            }

            active.PublicImageInfo = output;
            var graph = active.Graph!;
            graph.WorkingProgram = null;
            var previous = active.ColorState;
            if (output.Color is not RgbFrameColor rgb)
            {
                graph.WorkingStatus = WorkingPlanStatus.Unsupported;
                active.CurrentFrameColor = null;
                var interpretation = ManagedInputInterpretation.Unavailable;
                if (output.Color is IccRgbFrameColor)
                {
                    interpretation = interpretation.WithReferencePeak(
                        output.ToneOutputPeakNits ?? output.ReferencePeakNits, ManagedInputBasisOrigin.EffectOutput);
                }
                return new(previous.ProcessingEncoding, previous.Content, previous.MappingHistory, previous.ContextGeneration,
                    previous.ProcessingSemantics, interpretation);
            }

            var sameColor = input.Color == output.Color && input.Alpha == output.Alpha;
            if (!sameColor || active.CurrentFrameColor is null)
            {
                var source = PublicSourceColor.Describe(rgb.ColorSpace, output.Alpha);
                var actualColor = SourceRgbDescriptionResolver.BindPlacement(source, call.Scope.ColorOperation.InputPlacement.SdrWhiteNits);
                active.CurrentFrameColor = actualColor with
                {
                    FrozenColor = RgbFrameDescriptionResolver.Freeze(SourceRgbDescriptionResolver.View(source),
                        actualColor.Encoding, actualColor.Pixels, actualColor.RgbSemantics!)
                };
                active.Definitions = (active.Definitions ?? call.Scope.Definitions).WithItemSources(actualColor.Definitions);
            }

            // 次の公開エフェクトは発行済みの色をそのまま読める。作業色への変換計画は合成境界で求める。
            graph.WorkingStatus = WorkingPlanStatus.Pending;
            return EffectGraphColorTransition.Advance(previous, active.CurrentFrameColor, input, output, rgb, sameColor);
        }

        private bool ResolvePublicWorkingPlan(TimelineUpdateScope call, EffectSequenceState active)
        {
            var graph = active.Graph!;
            if (graph.WorkingStatus == WorkingPlanStatus.Pending)
            {
                var definitions = active.Definitions ?? call.Scope.Definitions;
                graph.WorkingStatus = TryInternalWorkingProgram(call, active.CurrentFrameColor!, definitions,
                    out graph.WorkingProgram)
                    ? WorkingPlanStatus.Supported
                    : WorkingPlanStatus.Unsupported;
            }

            return graph.WorkingStatus == WorkingPlanStatus.Supported;
        }

        private ID2D1Image ConvertPublicGraphForOrdinaryEffect(TimelineUpdateScope call, EffectSequenceState active)
        {
            var icc = (IccRgbFrameColor)active.PublicImageInfo!.Value.Color!;
            return ConvertPublicEffectGraph(call, active, ColorSpace.Rgb(RgbGamut.Srgb, TransferFunction.Srgb, icc.Luminance),
                limitToSrgbUnitRange: true);
        }

        private ID2D1Image ConvertPublicEffectGraph(TimelineUpdateScope call, EffectSequenceState active, ColorSpace target,
            bool preservePublication = false, bool limitToSrgbUnitRange = false)
        {
            var scope = call.Scope;
            var graph = active.Graph!;
            var input = active.PublicImageInfo!.Value;
            var bound = ColorManagement.TryGetHost();
            if (!bound.TryGet(out var colorHost))
            {
                throw new NotSupportedException($"The color effect host is unavailable ({bound.Status}).");
            }

            var binding = ColorGraphicsSession.TryBind(colorHost, scope.ExecutionGraphics);
            if (!binding.TryGet(out var session))
            {
                throw new NotSupportedException($"The color effect drawing session is unavailable ({binding.Status}).");
            }

            IColorTransformNode? node = null;
            try
            {
                var created = ((ColorGraphicsSession)session).CreateCompositionTransform();
                if (!created.TryGet(out node))
                {
                    throw new NotSupportedException($"The color effect graph converter is unavailable ({created.Status}).");
                }

                var whiteNits = scope.ColorOperation.InputPlacement.SdrWhiteNits;
                var plan = new ColorTransformPlan(new RgbFrameColor(target));
                var conditions = new ColorConversionConditions(whiteNits);
                var converted = node.Update(graph.Image, new(input, GetPublicEffectUpdateId(call, active)), plan, conditions);
                if (!converted.TryGet(out var output))
                {
                    throw new NotSupportedException($"The color effect output cannot be connected ({converted.Status}): {converted.Detail}");
                }

                if (limitToSrgbUnitRange)
                {
                    using var limited = DirectXIccGraph.ClampPremultipliedRgb(scope.NativeContext, node.Output);
                    graph.Replace(limited);
                    output = output with { ToneOutputPeakNits = null, ReferencePeakNits = target.Luminance.LinearUnitNits ?? whiteNits };
                }
                else
                {
                    graph.Replace(node.Output);
                }

                if (graph.StaticParentEffects is { } proof)
                {
                    if (input.Color is not RgbFrameColor)
                    {
                        InvalidateStaticParentEffects(active);
                    }
                    else
                    {
                        var conversion = new StaticParentConversion(input, plan, conditions, output);
                        if (preservePublication)
                        {
                            proof.FinalConversion = conversion;
                        }
                        else
                        {
                            proof.GroupConversions[active.Next] = conversion;
                        }
                    }
                }
                var ownedSession = session;
                session = null!;
                call.OwnGraphDependency(ownedSession);
                var ownedNode = node;
                node = null;
                call.OwnGraphDependency(ownedNode);
                if (!preservePublication)
                {
                    active.ColorState = AcceptPublicGraphColor(call, active, input, output);
                }
                return graph.Image;
            }
            finally
            {
                try { node?.Dispose(); } finally { session?.Dispose(); }
            }
        }
    }
}
