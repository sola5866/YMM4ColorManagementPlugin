using YMM4ColorManagementPlugin.Integration.Sources.FileInputs;
using YMM4ColorManagementPlugin.Integration.Sources.FileReads;
using YMM4ColorManagementPlugin.ColorModel.Compilation;
using System.Runtime.CompilerServices;
using YMM4ColorManagementPlugin.Integration.Sources.TimelineInputs;
using YMM4ColorManagementPlugin.Integration.VideoEffects.Adapters;
using YMM4ColorManagementPlugin.Integration.VideoEffects.Sequences;
using YMM4ColorManagementPlugin.Integration.VideoEffects.Updates;
using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.Color;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership;
using YMM4ColorManagementPlugin.Rendering.DirectX.Transforms.Encoding;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Player.Video;
using YMM4ColorManagementPlugin.ColorPipeline.Composition;
using YMM4ColorManagementPlugin.ColorPipeline.Effects;
using YMM4ColorManagementPlugin.ColorPipeline.Projects;
using YMM4ColorManagementPlugin.Rendering.DirectX.Transforms;
using YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration;
using YMM4ColorManagementPlugin.PluginApi;
using ColorSpace = YMM4ColorManagementPlugin.PluginApi.ColorSpace;

namespace YMM4ColorManagementPlugin.Integration.Composition.Timeline
{
    internal sealed partial class NativeTimelineCompositionConnection
    {
        private readonly IFrameUseFactory managedEffectUses = PipelineComposition.CreateFrameUseFactory();
        private readonly ConditionalWeakTable<ColorSpace, SourceRgbDescription> fileInputColors = new();

        internal long SceneConnectionQueriesSkippedForTests, FrameBufferConnectionQueriesSkippedForTests, RootTailQueriesSkippedForTests, FrozenCropConnectionsForTests;

        internal Action<DirectXColorEncodingFrameFactory, ColorEncodingDirection?>? SlotCreatedForTests
        {
            get; set;
        }
        internal Action<OrdinaryProcessorBinding>? BeforeOrdinaryForTests
        {
            get; set;
        }
        internal Action<DirectXTransformOutputLease>? AfterOrdinaryOutputForTests
        {
            get; set;
        }

        internal Action<ISourceOutput>? BeforeCanonicalInputForTests
        {
            get; set;
        }
        internal Action<ISourceOutput, ISourceOutput>? BeforeGeneratedEffectsForTests
        {
            get; set;
        }

        private void ExecuteInput(object effected, ISourceOutput input, NativeEffectSequence sequence, Action<ISourceOutput> original)
        {
            var call = RequireCall();
            var scope = call.Scope;
            if (call.ItemCompositionRoot?.ObserveStaticComposite == true)
            {
                call.StaticImageInputCount++;
            }

            sequence.RequireCurrent();
            call.Leaves.TryGetValue(input, out var leaf);
            var facts = NativeSourceInputObservation.Capture(effected, scope, input, leaf, bitmapProvenance, call.GeneratedTexts);
            var generated = facts.GeneratedRgb;
            if (generated is { IsEmpty: true, SuppressEffects: true })
            {
                ExecuteEmptyInput(call, effected, input, facts, sequence, original);
                return;
            }

            call.ComposedInputs.TryGetValue(input, out var nested);
            DirectXTransformOutputLease? completedDirectInput = null;
            if (nested is SceneCall pending && pending.DirectChild is not null)
            {
                var actual = call.Working;
                const string route = "direct-composite";
                var pendingColor = new EffectColorState(actual.Encoding, new(route, actual.Encoding, false, 0),
                    new([], route), call.ColorContext, actual.Semantics, pending.InputInterpretation);
                if (ExecuteInternalGraph(call, effected, input, facts, sequence, actual, pendingColor, scope.Definitions,
                    null, original, useInputGraph: true, requireInputCurrent: () => pending.RequireForInput(input), directComposite: true))
                {
                    return;
                }

                completedDirectInput = pending.CaptureDirectInput(input);
            }
            if (nested is FrameBufferInput framebuffer)
            {
                framebuffer.RequireForInput(input);
                if (call.Working is { } meaning)
                {
                    var actual = new EffectColorDescription(meaning.Encoding, meaning.Pixels, meaning.Semantics, EffectSignalKind.Other) { RgbSemantics = meaning.RgbSemantics };
                    var interpretation = framebuffer.InputInterpretation;
                    var c = new EffectColorState(actual.Encoding, new("native-framebuffer-graph", actual.Encoding, false, 0), new([], "native-framebuffer-graph"), call.ColorContext, actual.Semantics, interpretation);
                    if (ExecuteInternalGraph(call, effected, input, facts, sequence, actual, c, scope.Definitions, null, original,
                        requireInputCurrent: () => framebuffer.RequireForInput(input)))
                    {
                        return;
                    }
                }
                framebuffer.Materialize();
            }
            var video = Video.Import(input, scope, out var videoInterpretation, out var videoActual);
            if (video is not null)
            {
                call.Resources.Add(video);
            }

            var image = Image.Import(leaf, scope, out var imageInterpretation, out var imageActual, out var imageStorage, out var imagePublication,
                allowPreparedPlacement: call.ItemCompositionRoot?.ObserveStaticComposite == true
                    && sequence.AppliesItemTransform && sequence.Entries.Count == 0);
            if (image is not null)
            {
                call.Resources.Add(image);
            }
            if (call.StaticImageInputCount == 1 && facts.Item is YukkuriMovieMaker.Project.Items.ImageItem
                && imageStorage is not null && sequence.AppliesItemTransform && sequence.Entries.Count == 0)
            {
                call.StaticWorkingImageStorage = host.Identities.Get(imageStorage);
            }

            var canonical = completedDirectInput ?? image ?? video ?? nested?.Copy;

            var standardVideo = false;
            var filePublication = imagePublication;
            if (canonical is null && call.StandardVideoInputs is { } standardInputs && standardInputs.TryGetValue(input, out var standardInput)
                && ReferenceEquals(standardInput.Item, facts.Item))
            {
                standardVideo = true;
                filePublication = standardInput.Publication;
            }

            ColorImageInfo? declaredFileColor = null;
            if (canonical is null && filePublication is { } published)
            {
                if (published.Kind == ColorOutputKind.Empty)
                {
                    ExecuteEmptyInput(call, effected, input, facts, sequence, original);
                    return;
                }

                var described = StandardFileGraph.DescribeImage(imagePublication is not null ? leaf!.RequirePublishedFileBitmap() : input.Output, published);
                if (!described.TryGet(out var info))
                {
                    throw new InvalidOperationException($"The standard file source output is unavailable ({described.Status}).");
                }

                declaredFileColor = info;
            }

            EffectColorDescription nativeActual;
            GpuEncodingProgram? program = null;
            RgbColorDescription? inputColor = null;
            DirectXColorEncodingFrameFactory? slot = null;
            var standardGeneratedBasis = false;
            var placement = scope.ColorOperation.InputPlacement;
            if (canonical is not null)
            {
                generated = null;
            }

            if (canonical is null)
            {
                var source = generated?.Color;
                if (declaredFileColor is { Color: RgbFrameColor rgb })
                {
                    // Direct2D は不透明画素も描画中は α=1 の乗算済み入力として扱う。
                    source = fileInputColors.GetValue(rgb.ColorSpace, static space => PublicSourceColor.Describe(space, AlphaMode.Premultiplied));
                }

                // 画像を持つ透明の通知には色定義がない。照合済みの透明画素には既定の生成色を使う。
                var transparentText = generated is { IsEmpty: true } && facts.Item is YukkuriMovieMaker.Project.Items.TextItem;
                if (source is null && declaredFileColor is null && !transparentText)
                {
                    if (!facts.TrySelectStockSrgb(out var reason, assumeStandardVideo: standardVideo))
                    {
                        throw new NotSupportedException("Generated source color interpretation unavailable: " + reason);
                    }

                    standardGeneratedBasis = generated is null
                        && facts.Item is YukkuriMovieMaker.Project.Items.TextItem or YukkuriMovieMaker.Project.Items.VoiceItem or YukkuriMovieMaker.Project.Items.ShapeItem or YukkuriMovieMaker.Project.Items.TachieItem
                        && reason is not ("registered-color-managed-provider" or "configured-provider-descriptor");
                }

                var preparedColor = generatedInputColors.Prepare(source, placement.SdrWhiteNits);
                if (source is null)
                {
                    facts.RequireCurrent();
                }

                program = preparedColor.Program;
                inputColor = preparedColor.FrameColor;
                nativeActual = preparedColor.Actual;
            }
            else
            {
                nested?.RequireForInput(input);
                if ((imageActual ?? videoActual) is { } imported)
                {
                    nativeActual = imported;
                }
                else
                {
                    var header = canonical.Info;
                    var semantics = header.RgbSemantics
                        ?? throw new InvalidOperationException("The composed RGB input has no published color semantics.");
                    nativeActual = new(header.PixelEncoding, header.Encoding,
                        new(semantics.ReferenceKind, header.Encoding.ReferenceWhite, header.Encoding.NominalPeak),
                        EffectSignalKind.Other)
                    {
                        RgbSemantics = semantics,
                        FrozenColor = header.ColorOrNull
                    };
                }
            }
            var frame = scope.Token.Frame;
            var item = host.Identities.Get(facts.Item);
            var processor = host.Identities.Get(effected);
            var factory = host.Identities.Get(scope.Graphics);
            var binding = new BindingStamp(host.Generation, frame.Generation, host.Generation, scope.Identity.Stamp.DeviceGeneration, "ymm4-generated-input", 1);
            var effect = new EffectExecutionStamp(item.LocalId, processor.LocalId, factory.LocalId, frame.Generation, host.Generation, frame.Generation, frame.Generation, frame.Generation, call.ColorContext);
            var positions = sequence.Entries.Count == 0 ? Array.Empty<int>() : Enumerable.Range(0, sequence.Entries.Count).ToArray();
            var inputInterpretation = image is not null ? imageInterpretation : video is not null ? videoInterpretation : nested is not null ? nested.InputInterpretation
                : declaredFileColor is { Color: not RgbFrameColor } ? ManagedInputInterpretation.Unavailable
                : generated?.Color is not null || declaredFileColor is not null ? ManagedInputInterpretation.FromSource(new(item.ToString(), declaredFileColor is null ? "generated" : "standard-file",
                    nativeActual.Encoding, nativeActual.Semantics, nativeActual.Semantics.ReferenceWhiteNits))
                : EffectInputInterpretationFactory.FromProgram(item.ToString(), facts.Item is YukkuriMovieMaker.Project.Items.VideoItem ? "video" : facts.Item is YukkuriMovieMaker.Project.Items.ImageItem ? "image" : "generated", program!.Plan, placement, standardGeneratedBasis);
            if ((declaredFileColor ?? generated?.ImageInfo) is { } publishedInfo)
            {
                inputInterpretation = inputInterpretation.WithReferencePeak(publishedInfo.ToneOutputPeakNits ?? publishedInfo.ReferencePeakNits,
                    ManagedInputBasisOrigin.Source);
            }

            inputInterpretation = inputInterpretation.WithProcessingBasis(nativeActual.Encoding, nativeActual.Semantics);
            var finalInterpretation = inputInterpretation;
            var effectDefinitions = scope.Definitions.WithItemSources(nativeActual.Definitions);
            var color = new EffectColorState(nativeActual.Encoding, new("native-rgb-input", nativeActual.Encoding, false, 0),
                new([], "native-rgb-input"), call.ColorContext, nativeActual.Semantics, inputInterpretation);
            // 入力と合成の間にエフェクトがない場合は、入力境界でタイムラインカラースペースに変換できる。
            // それ以外のソースやエフェクト列では、元の RGB を引き継ぐ。
            var stockWorking = standardVideo && canonical is null && declaredFileColor is null && positions.Length == 0 && nativeActual.RgbSemantics is not null ? call.Working : null;
            var composedInput = nested is SceneCall;
            var directSource = composedInput || image is not null || video is not null || canonical is null && standardGeneratedBasis && facts.CanDrawGeneratedInputDirectly;
            Action<ISourceOutput>? composedNative = composedInput ? actual => { BeforeCanonicalInputForTests?.Invoke(actual); nested!.RequireForInput(input); original(actual); }
            : null;
            if (completedDirectInput is null && !scope.IsSelectedItem && directSource
                && ExecuteInternalGraph(call, effected, input, facts, sequence, nativeActual, color, effectDefinitions, image ?? video ?? (composedInput ? nested!.Copy : null), composedInput ? composedNative! : original, useInputGraph: composedInput, requireInputCurrent: composedInput ? () => nested!.RequireForInput(input) : null,
                    staticImageStorage: image is not null && imageStorage is not null ? host.Identities.Get(imageStorage) : null))
            {
                RememberStaticImage();
                return;
            }
            if (video is { IsVideoPlacementGraph: true })
            {
                video = video.CreateVideoPlacementReader(scope.Identity, scope.Context);
                call.Resources.Add(video);
                canonical = image ?? video;
            }
            if (image is not null)
            {
                host.Frames.StageManagedRetained(scope.Source, scope.Token, (ITransformOutputLease)image.Retain(), image.Use);
            }

            if (video is not null)
            {
                host.Frames.StageManagedRetained(scope.Source, scope.Token, (ITransformOutputLease)video.Retain(), video.Use);
            }

            if (canonical is null)
            {
                slot = CreateSlot(call);
            }

            Action<ISourceOutput> invoke = actual => { facts.RequireCurrent(); nested?.RequireForInput(input); sequence.RequireCurrent(); if (nested is not null) { BeforeCanonicalInputForTests?.Invoke(actual); } original(actual); sequence.RequireCurrent(); nested?.RequireForInput(input); facts.RequireCurrent(); };
            Action<NativeSourceInputExecution.DecodedBorrow, ISourceOutput, Action<ISourceOutput>>? execute = (borrow, actual, native) =>
                {
                    var initial = borrow.RetainProducer();
                    DirectXTransformOutputLease upstream;
                    try
                    {
                        upstream = (DirectXTransformOutputLease)initial.TakeLease();
                    }
                    finally { initial.Dispose(); }
                    call.Resources.Add(upstream);
                    if (declaredFileColor is { } declared)
                    {
                        ExecutePlannedInternalGraph(call, effected, actual, facts, sequence, nativeActual, borrow.Color, effectDefinitions,
                            upstream, native, new(null, ParentGroupBoundaries: true), useInputGraph: true,
                            requireInputCurrent: borrow.RequireCurrent, sourcePublication: declared);
                        finalInterpretation = call.InputInterpretations[effected];
                        return;
                    }

                    var active = new EffectSequenceState(facts, sequence, positions, upstream, borrow.Color, effected)
                    {
                        CurrentFrameColor = stockWorking is not null && borrow.Info.Stage == FrameStage.WorkingRgb ? stockWorking : nativeActual,
                        Definitions = effectDefinitions,
                        GeneratedImageInfo = generated?.ImageInfo,
                    };
                    if (call.Ordinary is not null)
                    {
                        throw new InvalidOperationException("Native generated ordinary loop reentered.");
                    }

                    call.Ordinary = active;
                    try
                    {
                        if (standardGeneratedBasis)
                        {
                            BeforeGeneratedEffectsForTests?.Invoke(input, actual);
                        }

                        native(actual);
                        CheckOrdinary(active);
                        if (active.Next != positions.Length)
                        {
                            throw new InvalidOperationException("Native ordinary effect iteration omitted a declared processor.");
                        }

                        finalInterpretation = active.ColorState.InputInterpretation;
                        if (scope.IsSelectedItem)
                        {
                            RememberSelectedItemColor(call, active);
                        }
                    }
                    finally { call.Ordinary = null; }
                };
            var pollSubtitleInputOutsideD2DLock = standardGeneratedBasis
                && facts.Item is YukkuriMovieMaker.Project.Items.VoiceItem
                && frame.Domain == ExecutionDomain.Preview
                && call.ItemCompositionRoot?.NativeUsage == TimelineSourceUsage.Playing;
            if (canonical is null)
            {
                var preparation = new NativeSourceInputPreparation(program!, color, nativeActual, inputColor, stockWorking, PreferDrawing: IsInteractiveRoot(call))
                {
                    PollIdentityInputOutsideD2DLock = pollSubtitleInputOutsideD2DLock,
                    // 動画の標準出力は、キャッシュへ戻った後に別の項目から上書きされ得る。
                    SnapshotSourcePixels = generated is not null || standardVideo && declaredFileColor is not null,
                    ReadRgbDrawing = leaf?.RgbDrawing is not null ? leaf.ReadRgbDrawing : null,
                };
                scope.Inputs.Execute(input, binding, effect, preparation,
                    effectDefinitions, slot!, invoke, executeDecoded: execute, plans: workingPlans, programs: workingPrograms);
            }
            else
            {
                scope.Inputs.ExecuteCanonical(input, canonical, color, invoke, execute,
                    useProducerImage: completedDirectInput is not null || video is not null || image is not null || nested is FrameBufferInput);
            }

            call.InputInterpretations[effected] = finalInterpretation;
            RememberStaticImage();

            void RememberStaticImage()
            {
                if (call.StaticImageInputCount != 1 || facts.Item is not YukkuriMovieMaker.Project.Items.ImageItem imageItem
                    || leaf is null || !sequence.AppliesItemTransform || sequence.Entries.Count != 0)
                {
                    return;
                }

                if (imageStorage is null && !leaf.IsEmptyImage
                    && bitmapProvenance.GetInputKind(leaf.ImageProvider, leaf.Devices) == StockBitmapProvenance.InputKind.StandardCompleted)
                {
                    leaf.RequireCurrent();
                    imageStorage = leaf.ImageProvider.Output;
                }
                if (imageStorage is not null)
                {
                    call.StaticImage = ObserveStaticImage(imageItem, input, effected, item, call.StaticWorkingImageStorage ?? host.Identities.Get(imageStorage), nativeActual);
                }

                StaticCompositeSnapshotProbeForTests?.Invoke($"image:{imageItem.Layer}:{(call.StaticImage is not null ? "accepted" : imageStorage is null ? "storage" : "drawing")}");
            }
        }

        private void RequireProcessorAdmission(IVideoEffectProcessor processor, TimelineUpdateScope call, object nativeOwner, YukkuriMovieMaker.Commons.IGraphicsDevicesAndContext graphics)
        {
            if (processor is not OrdinaryEffectProcessorAdapter adapter || !adapter.BelongsTo(call.Scope.Source.Root, nativeOwner, graphics))
            {
                throw new NotSupportedException("Native effect processor is outside the admitted color-management graph.");
            }
        }

        private EffectExecutionStamp BindEffectProcessor(TimelineUpdateScope call, EffectSequenceState active,
            OrdinaryProcessorBinding binding, OrdinaryEffectProcessorAdapter reader)
        {
            RequireProcessorAdmission(reader, call, active.NativeOwner!, active.Devices);
            var frame = call.Scope.Token.Frame;
            return active.Sequence.BindOrdinary(active.Positions[active.Next], binding, host.Identities,
                frame.Generation, frame.Generation, call.ColorContext);
        }

        private DirectXColorEncodingFrameFactory CreateSlot(TimelineUpdateScope call, ColorEncodingDirection? boundary = null)
        {
            var scope = call.Scope;
            var slot = new DirectXColorEncodingFrameFactory(scope.Identity, scope.Context, PipelineComposition.CreateFrameUseFactory(), (_, image) =>
            {
                using var shader = new ColorSpaceTransformShader(scope.ExecutionGraphics);
                shader.SetPassThrough(true);
                shader.SetInput(0, image, true);
                shader.SetInput(1, image, true);
                return shader.Output;
            });
            call.Slots.Add(slot);
            SlotCreatedForTests?.Invoke(slot, boundary);
            return slot;
        }
        private sealed class EffectSequenceState
        {
            internal readonly Action RequireFacts; internal readonly YukkuriMovieMaker.Commons.IGraphicsDevicesAndContext Devices;
            internal readonly NativeEffectSequence Sequence; internal readonly int[] Positions;
            internal YukkuriMovieMaker.Project.Items.IItem? SourceItem
            {
                get; init;
            }
            internal bool StartsParentGroup(int position) => Sequence.StartsParentGroup(Positions[position], SourceItem);
            internal DirectXTransformOutputLease Producer; internal EffectColorState ColorState;
            internal EffectColorDescription? CurrentFrameColor;
            internal ProjectColorDefinitionSnapshot? Definitions;
            internal OrdinaryEffectNativeLoop? Loop, PreviousOrdinaryLoop;
            internal int Next, IslandEnd; internal bool Dispatching, CallingNative; internal EffectExecutionStamp CurrentStamp;
            internal ItemGraph? Graph;
            internal ColorImageInfo? PublicImageInfo, PublicEffectInput;
            internal ColorImageInfo? GeneratedImageInfo;
            internal bool Empty;
            internal readonly object? NativeOwner;
            internal EffectSequenceState(NativeSourceInputObservation facts, NativeEffectSequence sequence, int[] positions, DirectXTransformOutputLease producer, EffectColorState color, object? nativeOwner = null)
                : this(facts.RequireCurrent, facts.Devices, sequence, positions, producer, color, nativeOwner) { SourceItem = facts.Item; }
            internal EffectSequenceState(Action requireFacts, YukkuriMovieMaker.Commons.IGraphicsDevicesAndContext devices, NativeEffectSequence sequence, int[] positions, DirectXTransformOutputLease producer, EffectColorState color, object? nativeOwner = null)
            {
                RequireFacts = requireFacts;
                Devices = devices;
                Sequence = sequence;
                Positions = positions;
                Producer = producer;
                ColorState = color;
                NativeOwner = nativeOwner;
            }
        }
        private void CheckOrdinary(EffectSequenceState active)
        {
            var call = RequireCall();
            if (!ReferenceEquals(call.Ordinary, active))
            {
                throw new InvalidOperationException("Native ordinary source callback changed.");
            }

            active.RequireFacts();
            active.Sequence.RequireCurrent();
        }
        private ID2D1Image? UpgradeNativeRgb(EffectSequenceState active, EffectExecutionStamp effect)
        {
            if (active.CurrentFrameColor?.RgbSemantics is not null)
            {
                return null;
            }

            var call = RequireCall();
            var scope = call.Scope;
            var output = NativeSourceInputExecution.AdaptRgb(host.Frames, scope.Source, scope.Token, active.Producer, scope.Context, effect, active.ColorState,
                active.Definitions ?? scope.Definitions, CreateSlot(call, ColorEncodingDirection.Encode),
                plans: workingPlans,
                programs: workingPrograms);
            call.Resources.Add(output);
            host.Frames.StageManagedRetained(scope.Source, scope.Token, (ITransformOutputLease)output.Retain(), output.Use);
            var meaning = new ManagedEffectProcessingSemantics(EffectReferenceKind.DisplayReferred, 100, output.Info.Encoding.NominalPeak);
            active.Producer = output;
            active.CurrentFrameColor = new(output.Info.PixelEncoding, output.Info.Encoding, meaning, EffectSignalKind.Other)
            {
                RgbSemantics = output.Info.RgbSemantics
            };
            active.ColorState = new(output.Info.PixelEncoding, active.ColorState.Content, active.ColorState.MappingHistory, active.ColorState.ContextGeneration, meaning,
                active.ColorState.InputInterpretation.WithProcessingBasis(output.Info.PixelEncoding, meaning));
            var owned = output.RetainNativeImage(scope.Context);
            call.Resources.Add(owned);
            return owned;
        }
        private NativeEffectUpdateResult DispatchOrdinary(OrdinaryProcessorBinding binding, ID2D1Image image, EffectDescription description,
            Func<ID2D1Image, EffectDescription, NativeEffectUpdateResult> native, OrdinaryEffectProcessorAdapter reader)
        {
            var call = RequireCall();
            var active = call.Ordinary ?? throw new InvalidOperationException("Native ordinary processor has no decoded source callback.");
            active.RequireFacts();
            if (active.Dispatching || active.Next >= active.Positions.Length)
            {
                throw new InvalidOperationException("Native ordinary processor repeated or reentered.");
            }

            var frame = call.Scope.Token.Frame;
            active.CurrentStamp = BindEffectProcessor(call, active, binding, reader);
            if (active.Empty)
            {
                return SkipEffectOnEmpty(active, image, description);
            }

            if (BeforeOrdinaryForTests is { } beforeOrdinary)
            {
                beforeOrdinary(binding);
                CheckOrdinary(active);
                active.CurrentStamp = binding.Execution(frame.Generation, frame.Generation, call.ColorContext);
            }
            active.Dispatching = true;
            try
            {
                if (active.Graph is { } graph)
                {
                    if (graph.ParentGroupBoundaries)
                    {
                        image = PrepareParentGroupInput(call, active, active.CurrentStamp, image, reader);
                    }

                    if (active.PublicImageInfo is { Color: IccRgbFrameColor })
                    {
                        image = ConvertPublicGraphForOrdinaryEffect(call, active);
                    }
                    return UpdateInternalGraph(call, active, image, description, native, reader);
                }
                image = PrepareParentGroupInput(call, active, active.CurrentStamp, image, reader);
                image = PrepareIccBoundary(call, active, image, toSrgb: true);
                if (active.Loop is null)
                {
                    image = UpgradeNativeRgb(active, active.CurrentStamp) ?? image;
                }

                if (active.Loop is null)
                {
                    var end = active.Next + 1;
                    // YMM4 は各行に到達した時点で初めて処理器を生成する。
                    // 処理器を判定できない行では借用を返す。RGB 出力は引き続きネイティブグラフを参照する。
                    while (end < active.Positions.Length && !active.StartsParentGroup(end)
                        && active.Sequence.TryGetWarmProcessor(active.NativeOwner, active.Positions[end])
                        is OrdinaryEffectProcessorAdapter { PublicGraphProcessor: null })
                    {
                        end++;
                    }

                    active.IslandEnd = end;
                    var scope = call.Scope;
                    if (active.CurrentFrameColor?.RgbSemantics is null)
                    {
                        throw new InvalidOperationException("Ordinary native processing requires the current RGB description.");
                    }

                    active.Loop = new(host.Frames, scope.Source, scope.Token, scope.Identity, scope.Context, active.Producer, active.ColorState,
                        active.CurrentFrameColor, managedEffectUses, end - active.Next, _ => active.CurrentStamp, scope.RequireCurrent);
                    call.Loops.Add(active.Loop);
                    call.Resources.Add(active.Loop);
                }
                var result = active.Loop.Update(active.CurrentStamp, image, description, (input, actual) =>
                {
                    active.CallingNative = true;
                    try
                    {
                        return native(input, actual);
                    }
                    finally { active.CallingNative = false; }
                }, active.PreviousOrdinaryLoop);
                CheckOrdinary(active);
                active.Next++;
                if (active.Next == active.IslandEnd)
                {
                    var final = active.Loop.RetainFinalOutput();
                    call.Resources.Add(final);
                    AfterOrdinaryOutputForTests?.Invoke(final);
                    if (final.Info.PixelEncoding.IsCanonical && final.Info.Stage == FrameStage.CanonicalWorking)
                    {
                        call.FinalOutputs.Add(final);
                    }

                    active.Producer = final;
                    active.ColorState = active.Loop.Color;
                    active.CurrentFrameColor = active.Loop.Actual;
                    if (CanHandOffUpdateGraph(call))
                    {
                        active.PreviousOrdinaryLoop = active.Loop;
                    }

                    active.Loop = null;
                }
                return result;
            }
            finally { active.Dispatching = false; }
        }

        private async Task ObserveProcessor(OrdinaryEffectProcessorAdapter processor, IVideoEffectProcessor raw)
        {
            try
            {
                await processor.CpuClosure.ConfigureAwait(false);
                FinalDrawingDisposed(processor);
                lock (gate)
                {
                    processors.Remove(processor);
                    processorReservations.Remove(raw);
                }
            }
            catch (Exception error) { RecordFailure(processor.CpuClosure.Exception ?? error); }
        }
    }
}
