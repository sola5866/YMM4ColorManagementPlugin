using YMM4ColorManagementPlugin.PluginApi.Bindings;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.FileSource;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.ColorModel.Compilation;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Completion;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Acquisition;
using System.Numerics;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership
{
    /// <summary>パイプラインの CPU 側の所有者一つと、独立したネイティブ出力参照を保持します。
    /// ネイティブ参照の隔離と上流の片付けを別々に確定し、出力が自分の入力の返却を循環して待つのを防ぎます。</summary>
    internal sealed partial class DirectXTransformOutputLease : ITransformOutputLease, IRetirementHandoff
    {
        private readonly object gate = new();
        private readonly Aggregate aggregate;
        private IDisposable? reference;
        private DirectXTransformOutputLease(Aggregate aggregate, IDisposable reference)
        {
            this.aggregate = aggregate;
            this.reference = reference;
        }
        public ColorFrameInfo Info
        {
            get
            {
                lock (gate)
                {
                    ObjectDisposedException.ThrowIf(reference is null, this);
                    return aggregate.Info;
                }
            }
        }
        public IFrameUse Use => aggregate.Owner;
        public ITransformOutputLease Retain()
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(reference is null, this);
                return new DirectXTransformOutputLease(aggregate, aggregate.Retain());
            }
        }
        IColorFrame IColorFrame.Retain() => Retain();
        public void Dispose() => DisposeAndRequiresHandoff();
        internal bool DisposeAndRequiresHandoff()
        {
            IDisposable? held;
            lock (gate)
            {
                held = reference;
                reference = null;
            }
            held?.Dispose();
            return aggregate.RequiresHandoff;
        }
        public void Abandon(CompletionUnknownReason reason) => aggregate.Owner.Abandon(reason);
        public void RequestHandoff() => aggregate.RequestHandoff();
        public Task CpuClosure => aggregate.Cpu.Task;
        public Task HandoffCompletion => aggregate.NativeCommit.Task;
        internal Task CleanupCompletion => aggregate.Cleanup.Task;
        internal bool IsUpdateGraph => aggregate.ScopeCurrent is not null;
        internal bool IsQueuedRoot => aggregate.CompleteQueuedRoot is not null;
        internal bool HasIndependentWorkingPixels(ID2D1DeviceContext context)
            => aggregate.IndependentWorkingPixels && IsIssuedBy(aggregate.Payload.Owner, context);
        internal void CompleteQueuedRoot() => aggregate.RequireQueuedRootCompletion();
        internal Consumer RegisterConsumer(DirectXCompletionMarker ownedMarker) => aggregate.RegisterConsumer(ownedMarker);
        internal Consumer RegisterRetirementConsumer() => aggregate.RegisterRetirementConsumer();
        internal bool IsIssuedBy(DirectXFrameIdentityOwner owner, ID2D1DeviceContext context) => aggregate.IsIssuedBy(owner, context);
        internal bool SharesAggregate(DirectXTransformOutputLease other) => ReferenceEquals(aggregate, other.aggregate);
        internal IFrameUseFactory UseFactory => aggregate.UseFactory;
        // 既存のネイティブ借用の範囲内か、対応するグラフの別名参照を作るときに呼び出す。
        // この証拠は評価権限を発行せず、ネイティブ資源も所有しない。
        internal DirectXValidatedSurface? GetValidatedSurface(ID2D1DeviceContext context, ColorFrameInfo frozen, ID2D1Image graph)
        {
            aggregate.ScopeCurrent?.Invoke();
            lock (aggregate.Gate)
            {
                return FrameBorrow.Matches(frozen, aggregate.Info) && aggregate.IsPayloadIssuedBy(aggregate.Payload.Owner, context)
                    && graph.NativePointer == aggregate.Payload.Image.NativePointer && aggregate.ValidatedSurface is { } surface
                    && surface.Matches(frozen, graph) ? surface : null;
            }
        }
        internal DirectXValidatedGraph? GetValidatedGraph(ID2D1DeviceContext context, ColorFrameInfo frozen, ID2D1Image graph)
        {
            aggregate.ScopeCurrent?.Invoke();
            lock (aggregate.Gate)
            {
                return FrameBorrow.Matches(frozen, aggregate.Info) && aggregate.IsPayloadIssuedBy(aggregate.Payload.Owner, context)
                    && graph.NativePointer == aggregate.Payload.Image.NativePointer && aggregate.ValidatedGraph is { } proof
                    && proof.Matches(frozen, graph) ? proof : null;
            }
        }
        // 再評価して同じ結果が得られるかと、値が受け入れ条件を満たすかは別に扱う。
        // 取り込んだ原画にも最初の数値検証が必要。この結果を引き継げるのは保持している
        // 同一のグラフだけで、ネイティブエフェクトの出力には自動で引き継がない。
        internal bool HasReplayStableGraph(ID2D1DeviceContext context, ColorFrameInfo frozen, ID2D1Image graph, bool unconditionalOnly = false)
        {
            aggregate.ScopeCurrent?.Invoke();
            lock (aggregate.Gate)
            {
                return aggregate.Accepted && !aggregate.closed && FrameBorrow.Matches(frozen, aggregate.Info)
                    && aggregate.IsPayloadIssuedBy(aggregate.Payload.Owner, context)
                    && graph.NativePointer != 0 && graph.NativePointer == aggregate.Payload.Image.NativePointer
                    && (aggregate.ReplayStableGraph || aggregate.ValidatedSurface is { } surface && surface.Matches(frozen, graph)
                        || !unconditionalOnly && aggregate.ValidatedGraph is { ReplayStable: true } proof && proof.Matches(frozen, graph));
            }
        }
        internal DirectXCstOwnedGraph? GetCstOwnedGraph(ID2D1DeviceContext context, ColorFrameInfo frozen, ID2D1Image graph)
        {
            aggregate.ScopeCurrent?.Invoke();
            lock (aggregate.Gate)
            {
                return aggregate.Accepted && !aggregate.closed && FrameBorrow.Matches(frozen, aggregate.Info)
                    && aggregate.IsPayloadIssuedBy(aggregate.Payload.Owner, context)
                    && graph.NativePointer == aggregate.Payload.Image.NativePointer
                    && aggregate.CstOwnedGraph is { } proof && proof.Matches(frozen, graph) ? proof : null;
            }
        }
        // 保持するのは COM ストレージだけ。評価する側は、対応する Update または Draw の権限を別途持つ必要がある。
        internal ID2D1Image RetainNativeImage(ID2D1DeviceContext context)
        {
            using var held = (DirectXTransformOutputLease)Retain();
            _ = RequireProducerIdentity(context, held.Info);
            if (aggregate.Placement is { } placement && !aggregate.HasPlacementImage)
            {
                if (placement.Transform == Matrix3x2.Identity)
                {
                    return placement.Bitmap.QueryInterface<ID2D1Image>();
                }

                using var affine = new Vortice.Direct2D1.Effects.AffineTransform2D(context);
                affine.TransformMatrix = placement.Transform;
                affine.BorderMode = BorderMode.Hard;
                affine.SetInput(0, placement.Bitmap, true);
                return affine.Output;
            }

            return aggregate.Payload.Image.QueryInterface<ID2D1Image>();
        }
        // 保持する出力が有効な間だけ借りられる。ネイティブ資源との対応は、
        // この出力を発行した相手と照合する。コンテキストや大域的な識別子では検索しない。
        internal DirectXFrameIdentityOwner RequireProducerIdentity(ID2D1DeviceContext context, ColorFrameInfo frozen)
        {
            using var held = (DirectXTransformOutputLease)Retain();
            if (!FrameBorrow.Matches(frozen, held.Info) || !aggregate.IsIssuedBy(aggregate.Payload.Owner, context) || frozen.Context != aggregate.Payload.Owner.Stamp)
            {
                throw new InvalidOperationException("Actual producer identity or context changed.");
            }

            return aggregate.Payload.Owner;
        }
        internal DirectXFrameInputLease AcquireInput(ID2D1DeviceContext context)
        {
            using var held = (DirectXTransformOutputLease)Retain();
            _ = RequireProducerIdentity(context, held.Info);
            RequireEvaluationImage();
            return DirectXFrameInputLease.Acquire(held, aggregate.Payload, context);
        }
        internal void Borrow(ID2D1DeviceContext context, IFrameReadTicket ticket, Consumer consumer, Action<ID2D1Image, ID2D1Image> callback)
            => BorrowCore(context, () => aggregate.Owner.IsReadTicketOpen(ticket), consumer, callback);
        internal void Borrow(ID2D1DeviceContext context, IFrameUpdateHold hold, Consumer consumer, Action<ID2D1Image, ID2D1Image> callback)
            => BorrowCore(context, () => aggregate.Owner.IsUpdateHoldOpen(hold), consumer, callback);
        private void BorrowCore(ID2D1DeviceContext context, Func<bool> ticketOpen, Consumer consumer, Action<ID2D1Image, ID2D1Image> callback)
        {
            ArgumentNullException.ThrowIfNull(callback);
            using var held = (DirectXTransformOutputLease)Retain();
            RequireEvaluationImage();
            aggregate.BeginCall(consumer);
            try
            {
                Check();
                callback(aggregate.Payload.Image, aggregate.Payload.Layout);
                Check();
            }
            finally { aggregate.EndCall(); }
            void Check()
            {
                if (!ticketOpen() || !aggregate.IsIssuedBy(aggregate.Payload.Owner, context))
                {
                    throw new InvalidOperationException("Native output evaluation requires its exact open CPU ticket and live payload.");
                }
            }
        }

        private void RequireEvaluationImage()
        {
            if (IsVideoPlacementGraph && !HasVideoPlacementImage)
            {
                throw new InvalidOperationException("Video placement metadata requires a reader graph.");
            }
        }
        // 出力元の完了証拠は借用し、対応する実キューの完了済みクエリを要求する。
        // 入力参照は成功時にだけ移り、失敗時はすべて呼び出し側に残る。
        internal bool CanAliasCompletedGraph(ID2D1DeviceContext context, ColorFrameInfo frozen, ID2D1Image graph)
        {
            aggregate.ScopeCurrent?.Invoke();
            using var held = (DirectXTransformOutputLease)Retain();
            lock (aggregate.Gate)
            {
                return aggregate.ScopeCurrent is null && aggregate.Accepted && !aggregate.closed && FrameBorrow.Matches(frozen, aggregate.Info)
                    && frozen.SemanticBounds == frozen.RasterBounds && frozen.DrawingBounds == frozen.RasterBounds
                    && frozen.LayoutBounds == frozen.RasterBounds
                    && aggregate.IsPayloadIssuedBy(aggregate.Payload.Owner, context)
                    && graph.NativePointer != 0 && graph.NativePointer == aggregate.Payload.Image.NativePointer
                    && (HasVideoPlacementImage || GetValidatedSurface(context, frozen, graph) is not null
                        || GetValidatedGraph(context, frozen, graph) is not null || GetCstOwnedGraph(context, frozen, graph) is not null);
            }
        }
        // ここでは画像を評価しない。対象の変更不可グラフと、その出力元の
        // 完了済み処理を再利用し、CPU 側の所有者だけを新しく作る。
        internal DirectXTransformOutputLease CreateCompletedGraphAlias(DirectXFrameIdentityOwner identity, ID2D1DeviceContext context,
            ColorFrameInfo frozen, ID2D1Image graph, Func<ResourceStamp, ColorFrameInfo> makeHeader, IFrameUseFactory factory,
            IColorFrame ownedInput)
        {
            using var held = (DirectXTransformOutputLease)Retain();
            if (!IsIssuedBy(identity, context) || !CanAliasCompletedGraph(context, frozen, graph)
                || ownedInput is not DirectXTransformOutputLease native || !SharesAggregate(native))
            {
                throw new InvalidOperationException("Completed graph alias differs from its retained accepted producer.");
            }

            return CreateCore(identity, context, graph, graph, makeHeader, factory, [ownedInput], null,
                GetValidatedSurface(context, frozen, graph), GetValidatedGraph(context, frozen, graph), GetCstOwnedGraph(context, frozen, graph),
                HasReplayStableGraph(context, frozen, graph, unconditionalOnly: true), placement: aggregate.Placement, hasPlacementImage: HasVideoPlacementImage);
        }
        internal bool IsVideoPlacementGraph => aggregate.Placement is not null;
        internal bool HasVideoPlacementImage => aggregate.HasPlacementImage;

        // 固定ノードの読み手は、現在の公開リースを保持して面と整数移動量を借りる。
        internal ID2D1Image? RetainVideoPlacementBitmap(ID2D1DeviceContext context, out Matrix3x2 transform)
        {
            using var held = (DirectXTransformOutputLease)Retain();
            _ = RequireProducerIdentity(context, held.Info);
            if (aggregate.Placement is not { } placement)
            {
                transform = default;
                return null;
            }

            transform = placement.Transform;
            return placement.Bitmap.QueryInterface<ID2D1Image>();
        }

        internal sealed record VideoPlacement(ID2D1Image Bitmap, Matrix3x2 Transform);

        internal DirectXTransformOutputLease? TryCreateIntegerVideoPlacement(DirectXFrameIdentityOwner identity, ID2D1DeviceContext context,
            ColorFrameInfo frozen, Matrix3x2 transform, FrameBounds bounds, VideoFileSourceUpdateContext update)
        {
            var bitmap = aggregate.Payload.Image;
            // 整数移動は実際に受け入れた不変面とその寿命だけを要求する。画素の数値検証結果は発行しない。
            if (aggregate.VideoPublicationCurrent is not { } current)
            {
                return null;
            }

            // 更新の現行性と面の証明は、境界を算出した後の発行時点で照合する。
            IColorFrame? owned = Retain();
            try
            {
                var placed = CreateCore(identity, context, bitmap, bitmap, resource =>
                {
                    update.RequireCurrent();
                    if (!IsIssuedBy(identity, context) || !FrameBorrow.Matches(frozen, aggregate.Info)
                        || bitmap.NativePointer == 0 || !current())
                    {
                        throw new InvalidOperationException("Video placement source changed before issuance.");
                    }

                    return VideoPlacementHeader(frozen, frozen.Frame, frozen.Context, resource, FrameStage.SourceRgb,
                        bounds, frozen.Color);
                }, update.FrameUses, [owned], null, null, null, placement: new(bitmap, transform));
                owned = null;
                return placed;
            }
            finally { owned?.Dispose(); }
        }

        // 通常の読み手に、配置画像と同じ公開面を保持する Update リースを渡す。
        internal DirectXTransformOutputLease CreateVideoPlacementReader(DirectXFrameIdentityOwner identity, ID2D1DeviceContext context)
        {
            if (aggregate.Placement is not { } placement || aggregate.HasPlacementImage || !IsIssuedBy(identity, context))
            {
                throw new InvalidOperationException("Video placement reader requires its issuing Update.");
            }

            IColorFrame? owned = Retain();
            try
            {
                using var image = RetainNativeImage(context);
                var frozen = owned.Info;
                var result = CreateCore(identity, context, image, image, resource =>
                    VideoPlacementHeader(frozen, frozen.Frame, frozen.Context, resource, frozen.Stage, frozen.RasterBounds, frozen.Color),
                    aggregate.UseFactory, [owned], null, null, null, replayStableGraph: true, placement: placement, hasPlacementImage: true);
                owned = null;
                return result;
            }
            finally { owned?.Dispose(); }
        }

        private static ColorFrameInfo VideoPlacementHeader(ColorFrameInfo frozen, FrameStamp frame, ExecutionContextStamp context,
            ResourceStamp resource, FrameStage stage, FrameBounds bounds, RgbColorDescription color)
            => new(color.Semantics, frame, frozen.Binding, context, resource,
                stage, color.Pixels, PixelFormat.Rgba32Float, FrameStorageKind.DeferredGraph, DrawPrecision.Float32,
                null, frozen.IsPremultiplied, false, false, bounds, bounds, bounds, bounds, frozen.Storage,
                DirectXCanonicalSurfaceCopy.VideoPlacementGraph, frozen.Metadata, pixelEncoding: color.Encoding, color: color);

        // 受取側の Update に付け替える前に、公開元と読み手が同じキューであることを照合する。
        internal DirectXTransformOutputLease? TryImportCompletedRgbSurface(ID2D1DeviceContext sourceContext, IFrameReadTicket read,
            DirectXFrameIdentityOwner identity, ID2D1DeviceContext context, IFrameUpdateReadAuthority destination,
            IFrameUseFactory factory, Action requireSourceCurrent, EffectColorDescription color)
        {
            using var held = (DirectXTransformOutputLease)Retain();
            var frozen = held.Info;
            var sourceIdentity = RequireProducerIdentity(sourceContext, frozen);
            Check();
            if (sourceIdentity.NativeD2dDeviceIdentity != identity.NativeD2dDeviceIdentity
                || sourceIdentity.Stamp.DeviceId != identity.Stamp.DeviceId || sourceIdentity.Stamp.QueueId != identity.Stamp.QueueId
                || frozen.Frame.Domain != ExecutionDomain.Input || destination.Frame.Domain is not (ExecutionDomain.Preview or ExecutionDomain.Export)
                || frozen.Stage != FrameStage.SourceRgb || frozen.PixelFormat != PixelFormat.Rgba32Float || frozen.Precision != DrawPrecision.Float32
                || frozen.SemanticBounds != frozen.RasterBounds || frozen.DrawingBounds != frozen.RasterBounds || frozen.LayoutBounds != frozen.RasterBounds)
            {
                return null;
            }

            var image = aggregate.Payload.Image;
            var surface = GetValidatedSurface(sourceContext, frozen, image);
            var placement = IsVideoPlacementGraph;
            if (surface is null && !placement)
            {
                return null;
            }

            var importColor = frozen.ColorOrNull is not { } known ? null :
                color.Encoding.Equals(frozen.PixelEncoding) && color.Pixels == frozen.Encoding && color.RgbSemantics == frozen.RgbSemantics ? known :
                RgbFrameDescriptionResolver.Freeze(known.Definitions, color.Encoding, color.Pixels,
                    color.RgbSemantics ?? throw new InvalidOperationException("RGB import semantics missing"));
            IColorFrame? owned = Retain();
            DirectXTransformOutputLease? result = null;
            try
            {
                result = CreateCore(identity, context, image, image, resource =>
                {
                    Check();
                    var header = new ColorFrameInfo(color.RgbSemantics ?? throw new InvalidOperationException("RGB import semantics missing"),
                        destination.Frame, frozen.Binding, destination.Context, resource, FrameStage.ProcessedRgb, color.Pixels,
                        PixelFormat.Rgba32Float, FrameStorageKind.DeferredGraph, DrawPrecision.Float32, null, true, false, false,
                        frozen.SemanticBounds, frozen.DrawingBounds, frozen.LayoutBounds, frozen.RasterBounds, frozen.Storage,
                        placement ? DirectXCanonicalSurfaceCopy.VideoPlacementGraph : "native-video-canonical-transfer", frozen.Metadata, pixelEncoding: color.Encoding, color: importColor);
                    if (surface is not null && !surface.Matches(header, image))
                    {
                        throw new InvalidOperationException("RGB import surface geometry changed.");
                    }

                    Check();
                    return header;
                }, factory, [owned], null, surface, null, placement: aggregate.Placement);
                owned = null;
                Check();
                return result;
            }
            catch (Exception failure)
            {
                var errors = new List<Exception> { failure };
                try
                {
                    result?.Dispose();
                }
                catch (Exception cleanup) { errors.Add(cleanup); }
                try
                {
                    owned?.Dispose();
                }
                catch (Exception cleanup) { errors.Add(cleanup); }
                if (errors.Count > 1)
                {
                    throw new AggregateException("RGB import alias cleanup failed.", errors);
                }

                throw;
            }
            void Check()
            {
                requireSourceCurrent();
                identity.RequireHealthyDevice(context);
                if (!aggregate.Owner.IsReadTicketOpen(read) || !aggregate.Accepted || aggregate.closed
                    || !FrameBorrow.Matches(frozen, held.Info) || !IsIssuedBy(sourceIdentity, sourceContext)
                    || !destination.IsCurrent || destination.Context != identity.Stamp || !identity.IsCurrent(context))
                {
                    throw new InvalidOperationException("RGB import source ticket or destination authority changed.");
                }

                requireSourceCurrent();
            }
        }
        internal static DirectXTransformOutputLease Create(DirectXFrameIdentityOwner identity, ID2D1DeviceContext context,
            ID2D1Image image, ID2D1Image layout, Func<ResourceStamp, ColorFrameInfo> makeHeader, IFrameUseFactory factory,
            DirectXCompletionMarker producerProof, IReadOnlyList<IColorFrame> ownedInputs, IDirectXFrameNativeStorage? ownedStorage = null)
            => Create(identity, context, image, layout, makeHeader, factory, producerProof, ownedInputs, ownedStorage, null);
        internal static DirectXTransformOutputLease Create(DirectXFrameIdentityOwner identity, ID2D1DeviceContext context,
            ID2D1Image image, ID2D1Image layout, Func<ResourceStamp, ColorFrameInfo> makeHeader, IFrameUseFactory factory,
            DirectXCompletionMarker producerProof, IReadOnlyList<IColorFrame> ownedInputs, IDirectXFrameNativeStorage? ownedStorage,
            DirectXValidatedSurface? validatedSurface, DirectXValidatedGraph? validatedGraph = null, DirectXCstOwnedGraph? cstOwnedGraph = null,
            bool replayStableGraph = false, bool independentWorkingPixels = false)
        {
            ArgumentNullException.ThrowIfNull(makeHeader);
            ArgumentNullException.ThrowIfNull(factory);
            ArgumentNullException.ThrowIfNull(producerProof);
            ArgumentNullException.ThrowIfNull(ownedInputs);
            if (producerProof.Stamp != identity.Stamp || producerProof.Poll(identity.Stamp) != CompositeFrameStatus.Success || !identity.IsCurrent(context))
            {
                throw new InvalidOperationException("Native output requires matching actual producer completion.");
            }

            return CreateCore(identity, context, image, layout, makeHeader, factory, ownedInputs, ownedStorage,
                validatedSurface, validatedGraph, cstOwnedGraph, replayStableGraph, independentWorkingPixels: independentWorkingPixels);
        }
        // 同じ即時キューの同梱プレビューだけが、実体化後の完了確認を遅らせられる。
        internal static DirectXTransformOutputLease CreateQueuedRoot(DirectXFrameIdentityOwner identity, ID2D1DeviceContext context,
            ID2D1Image image, ID2D1Image layout, Func<ResourceStamp, ColorFrameInfo> makeHeader, IFrameUseFactory factory,
            IReadOnlyList<IColorFrame> ownedInputs, IDirectXFrameNativeStorage storage, Action complete)
            => CreateCore(identity, context, image, layout, resource =>
            {
                var header = makeHeader(resource);
                if (header.Frame.Domain != ExecutionDomain.Preview || header.Stage != FrameStage.WorkingRgb
                    || header.PixelFormat != PixelFormat.Rgba32Float || header.Precision != DrawPrecision.Float32)
                {
                    throw new InvalidOperationException("Queued root requires the preview Working FP32 surface.");
                }
                return header;
            }, factory, ownedInputs, storage, null, null, replayStableGraph: true, completeQueuedRoot: complete,
                independentWorkingPixels: true);
        // このコールバック内でキャプチャーや変換に直ちに渡す RGB グラフ。
        // 出力元の処理完了は証明せず、完了済み画像の別名参照にもならない。
        internal static DirectXTransformOutputLease CreateForUpdateGraph(DirectXFrameIdentityOwner identity, ID2D1DeviceContext context,
            ID2D1Image image, ID2D1Image layout, Func<ResourceStamp, ColorFrameInfo> makeHeader, IFrameUseFactory factory,
            IReadOnlyList<IColorFrame> ownedInputs, IFrameUpdateReadAuthority authority, Action requireScopeCurrent, IDirectXFrameNativeStorage? ownedStorage = null)
        {
            ArgumentNullException.ThrowIfNull(identity);
            ArgumentNullException.ThrowIfNull(context);
            ArgumentNullException.ThrowIfNull(makeHeader);
            ArgumentNullException.ThrowIfNull(ownedInputs);
            ArgumentNullException.ThrowIfNull(authority);
            ArgumentNullException.ThrowIfNull(requireScopeCurrent);
            void Check()
            {
                requireScopeCurrent();
                if (!authority.IsCurrent || authority.Context != identity.Stamp || !identity.IsCurrent(context))
                {
                    throw new InvalidOperationException("Update graph requires its exact live callback authority.");
                }
            }
            Check();
            if (ownedInputs.Any(input => input.Info.Frame != authority.Frame || input.Info.Context != authority.Context))
            {
                throw new InvalidOperationException("Update graph inputs differ from the callback frame/context.");
            }

            return CreateCore(identity, context, image, layout, resource =>
            {
                Check();
                var header = makeHeader(resource);
                if (header.Frame != authority.Frame || header.Context != authority.Context || header.RgbSemantics is null
                    || header.PixelFormat != PixelFormat.Rgba32Float || header.Precision != DrawPrecision.Float32 || header.Transport != FrameStorageKind.DeferredGraph)
                {
                    throw new InvalidOperationException("Update graph requires exact callback RGBv2 metadata.");
                }

                Check();
                return header;
            }, factory, ownedInputs, ownedStorage, null, null, scopeCurrent: Check);
        }
        // メタデータだけを変える参照。受理済みの出力元が完了を証明している。
        // 画像の評価や、呼び出し側が提示する完了情報の受け入れは行わない。
        internal DirectXTransformOutputLease? TryCreateValidatedAlias(ID2D1DeviceContext context, ColorFrameInfo frozen,
            EffectExecutionStamp effect, bool allowCstOwned = false)
            => TryCreateValidatedAliasCore(context, frozen, effect, allowCstOwned, false);

        internal DirectXTransformOutputLease? TryCreateValidatedFormatAlias(ID2D1DeviceContext context, ColorFrameInfo frozen,
            EffectExecutionStamp effect)
            => TryCreateValidatedAliasCore(context, frozen, effect, false, true, frozen.RgbSemantics is not null);

        private DirectXTransformOutputLease? TryCreateValidatedAliasCore(ID2D1DeviceContext context, ColorFrameInfo frozen,
            EffectExecutionStamp effect, bool allowCstOwned, bool allowEncoded, bool allowRawRgb = false)
        {
            using var held = (DirectXTransformOutputLease)Retain();
            _ = RequireProducerIdentity(context, frozen);
            RequireEvaluationImage();
            var surface = GetValidatedSurface(context, frozen, aggregate.Payload.Image);
            var graph = GetValidatedGraph(context, frozen, aggregate.Payload.Image);
            var cst = allowCstOwned ? GetCstOwnedGraph(context, frozen, aggregate.Payload.Image) : null;
            var rawRgb = allowRawRgb && frozen.RgbSemantics is not null && frozen.PixelFormat == PixelFormat.Rgba32Float && frozen.Precision == DrawPrecision.Float32;
            if ((!allowEncoded && (frozen.Stage != FrameStage.CanonicalWorking || !frozen.PixelEncoding.IsCanonical))
                || (!rawRgb && surface is null && graph is null && cst is null))
            {
                return null;
            }

            lock (aggregate.Gate)
            {
                if (!aggregate.Accepted || aggregate.closed)
                {
                    throw new InvalidOperationException("Alias producer is no longer accepted.");
                }
            }

            IColorFrame? owned = Retain();
            try
            {
                var result = CreateCore(aggregate.Payload.Owner, context, aggregate.Payload.Image, aggregate.Payload.Layout,
                    resource => frozen.RgbSemantics is { } rgb ? new ColorFrameInfo(rgb, frozen.Frame, frozen.Binding, frozen.Context, resource, frozen.Stage, frozen.Encoding, frozen.PixelFormat,
                        frozen.Transport, frozen.Precision, frozen.SurfaceFormat, frozen.IsPremultiplied, false, false,
                        frozen.SemanticBounds, frozen.DrawingBounds, frozen.LayoutBounds, frozen.RasterBounds, frozen.Storage,
                        "native-effect-validated-input-alias", frozen.Metadata, effect, frozen.PixelEncoding, color: frozen.ColorOrNull)
                        { IccColor = frozen.IccColor, PublishedColorOrigin = frozen.PublishedColorOrigin } :
                        new(frozen.Frame, frozen.Binding, frozen.Context, resource, frozen.Stage, frozen.Encoding, frozen.PixelFormat,
                        frozen.Transport, frozen.Precision, frozen.SurfaceFormat, frozen.IsPremultiplied, false, false,
                        frozen.SemanticBounds, frozen.DrawingBounds, frozen.LayoutBounds, frozen.RasterBounds, frozen.Storage,
                        "native-effect-validated-input-alias", frozen.Metadata, effect, frozen.PixelEncoding),
                    aggregate.UseFactory, [owned], null, surface, graph, cst, HasReplayStableGraph(context, frozen, aggregate.Payload.Image, unconditionalOnly: true), aggregate.ScopeCurrent);
                owned = null;
                return result;
            }
            catch (Exception failure)
            {
                try
                {
                    owned?.Dispose();
                }
                catch (Exception cleanup) { throw new AggregateException(failure, cleanup); }
                throw;
            }
        }
        // 実際の原画変換が完了した後に発行した変更不可のサーフェスだけを受け取る。
        // 平行移動では GPU 処理も Input フレームも追加しない。
        internal static DirectXTransformOutputLease CreateCompletedOriginal(DirectXFrameIdentityOwner identity,
            ID2D1DeviceContext context, ID2D1Image graph, Func<ResourceStamp, ColorFrameInfo> makeHeader,
            IFrameUseFactory factory, DirectXCompletedOriginalImage completed, IDirectXFrameNativeStorage ownedStorage)
        {
            _ = completed.BorrowBitmap();
            if (completed.Context.DeviceId != identity.Stamp.DeviceId || completed.Context.QueueId != identity.Stamp.QueueId
                || !identity.IsCurrent(context))
            {
                throw new InvalidOperationException("original-image-completed-device-mismatch");
            }

            return CreateCore(identity, context, graph, graph, makeHeader, factory, [], ownedStorage, null, null, replayStableGraph: true);
        }
        internal static DirectXTransformOutputLease CreateReadyOnVideoSourceQueue(DirectXFrameIdentityOwner identity,
            ID2D1DeviceContext context, ID2D1Bitmap1 bitmap, Func<ResourceStamp, ColorFrameInfo> makeHeader,
            IFrameUseFactory factory, IDirectXFrameNativeStorage ownedStorage, Func<bool> readablePixelsCurrent)
        {
            identity.RequireHealthyDevice(context);
            if (!readablePixelsCurrent())
            {
                throw new InvalidOperationException("video-producer-publication-stale");
            }

            return CreateCore(identity, context, bitmap, bitmap, resource =>
            {
                identity.RequireHealthyDevice(context);
                if (!readablePixelsCurrent())
                {
                    throw new InvalidOperationException("video-producer-publication-stale");
                }

                return makeHeader(resource);
            }, factory, [], ownedStorage, null, null, videoPublicationCurrent: readablePixelsCurrent);
        }

        private static DirectXTransformOutputLease CreateCore(DirectXFrameIdentityOwner identity, ID2D1DeviceContext context,
            ID2D1Image image, ID2D1Image layout, Func<ResourceStamp, ColorFrameInfo> makeHeader, IFrameUseFactory factory,
            IReadOnlyList<IColorFrame> ownedInputs, IDirectXFrameNativeStorage? ownedStorage,
            DirectXValidatedSurface? validatedSurface, DirectXValidatedGraph? validatedGraph, DirectXCstOwnedGraph? cstOwnedGraph = null,
            bool replayStableGraph = false, Action? scopeCurrent = null, Action? completeQueuedRoot = null,
            bool independentWorkingPixels = false, VideoPlacement? placement = null, bool hasPlacementImage = false,
            Func<bool>? videoPublicationCurrent = null)
        {
            var inputs = ownedInputs.ToArray();
            if (inputs.Any(value => value is not IRetirementHandoff) || inputs.Distinct(ReferenceEqualityComparer.Instance).Count() != inputs.Length)
            {
                throw new ArgumentException("Owned input references require separate retirement handoff.");
            }

            DirectXFramePayload? payload = null;
            FrameUseAcquisition? acquisition = null;
            Aggregate? aggregate = null;
            try
            {
                payload = identity.Issue(image, layout);
                var header = makeHeader(payload.Resource);
                if (header.Context != identity.Stamp || header.Resource != payload.Resource || !payload.IsCurrent(context))
                {
                    throw new InvalidOperationException("Native output header differs from issued payload.");
                }

                aggregate = new(header, payload, inputs, ownedStorage, factory);
                aggregate.ScopeCurrent = scopeCurrent;
                aggregate.CompleteQueuedRoot = completeQueuedRoot;
                aggregate.ReplayStableGraph = replayStableGraph;
                aggregate.IndependentWorkingPixels = independentWorkingPixels;
                aggregate.VideoPublicationCurrent = videoPublicationCurrent;
                aggregate.Placement = placement;
                aggregate.HasPlacementImage = hasPlacementImage;
                aggregate.ValidatedSurface = validatedSurface is { } surface && surface.Matches(header, payload.Image) ? surface : null;
                aggregate.ValidatedGraph = validatedGraph is { } proof && proof.Matches(header, payload.Image) ? proof : null;
                aggregate.CstOwnedGraph = cstOwnedGraph is { } cst && cst.Matches(header, payload.Image) ? cst : null;
                acquisition = factory.Create(header.Frame, header.Context, aggregate.Retired, _ => aggregate.RequestHandoff(), aggregate);
                aggregate.Owner = acquisition.Owner;
                if (acquisition.Owner.Frame != header.Frame || acquisition.Owner.Context != header.Context || acquisition.Owner.State != FrameUseState.UpdateOpen || aggregate.closed || !payload.IsCurrent(context))
                {
                    throw new InvalidOperationException("Native output CPU owner changed during acquisition.");
                }

                scopeCurrent?.Invoke();
                var result = new DirectXTransformOutputLease(aggregate, acquisition.InitialReference);
                if (!aggregate.TryAccept())
                {
                    throw new InvalidOperationException("Native output closed before ownership transfer.");
                }

                return result;
            }
            catch (Exception failure)
            {
                var errors = new List<Exception> { failure };
                // 入力の所有権は移らない。取得中にファクトリーから呼び戻された場合、
                // この非公開のネイティブ資源だけを閉じられる。借用した入力の引き渡しは開始できない。
                if (aggregate is not null)
                {
                    aggregate.CancelAcquisition();
                }

                try
                {
                    acquisition?.InitialReference.Dispose();
                }
                catch (Exception cleanup) { errors.Add(cleanup); }
                try
                {
                    payload?.Dispose();
                }
                catch (Exception cleanup) { errors.Add(cleanup); }
                if (errors.Count > 1)
                {
                    throw new AggregateException("Native output acquisition cleanup failed.", errors);
                }

                throw;
            }
        }
        internal sealed class Consumer : IDisposable
        {
            private readonly Aggregate aggregate;
            private readonly int thread = Environment.CurrentManagedThreadId;
            private IDisposable? reference;
            internal bool Proven, Closed, GraphClosed;
            // 単独利用のマーカー。返却単位に登録した出力はマーカーを所有しない。
            internal readonly DirectXCompletionMarker Marker;
            internal Consumer(Aggregate aggregate, IDisposable reference, DirectXCompletionMarker? ownedMarker)
            {
                this.aggregate = aggregate;
                this.reference = reference;
                Marker = ownedMarker!;
            }
            internal CompositeFrameStatus Enqueue(ExecutionContextStamp exact, DirectXCompletionMarker.SubmissionBatch? batch = null) => Query(exact, false, batch);
            internal CompositeFrameStatus Poll(ExecutionContextStamp exact) => Query(exact, true);

            // 返却単位が全出力を閉じてから提出し、共有クエリが成功した時だけ各参照を完了にする。
            internal CompositeFrameStatus ReportRetirement(ExecutionContextStamp exact, bool completed)
            {
                lock (aggregate.Gate)
                {
                    var status = CheckAccess(exact);
                    if (status != CompositeFrameStatus.Success)
                    {
                        return status;
                    }

                    if (completed)
                    {
                        Proven = true;
                    }
                    else
                    {
                        GraphClosed = true;
                    }
                    return CompositeFrameStatus.Success;
                }
            }

            private CompositeFrameStatus CheckAccess(ExecutionContextStamp exact)
            {
                if (aggregate.closed || Closed)
                {
                    return CompositeFrameStatus.ProviderStopped;
                }

                if (Environment.CurrentManagedThreadId != thread)
                {
                    return CompositeFrameStatus.WrongThread;
                }

                if (exact != aggregate.Info.Context)
                {
                    return CompositeFrameStatus.WrongDevice;
                }

                return aggregate.calls == 0 ? CompositeFrameStatus.Success : CompositeFrameStatus.Busy;
            }

            private CompositeFrameStatus Query(ExecutionContextStamp exact, bool poll, DirectXCompletionMarker.SubmissionBatch? batch = null)
            {
                lock (aggregate.Gate)
                {
                    var status = CheckAccess(exact);
                    if (status != CompositeFrameStatus.Success)
                    {
                        return status;
                    }

                    if (!poll)
                    {
                        GraphClosed = true;
                    }

                    aggregate.calls++;
                }
                try
                {
                    var status = poll ? Marker.Poll(exact) : Marker.Enqueue(exact, batch);
                    if (poll && status == CompositeFrameStatus.Success && !aggregate.MarkProven(this))
                    {
                        return CompositeFrameStatus.ProviderStopped;
                    }

                    if (status is not (CompositeFrameStatus.Success or CompositeFrameStatus.Busy or CompositeFrameStatus.WrongDevice or CompositeFrameStatus.WrongThread))
                    {
                        aggregate.RequestHandoff();
                    }

                    return status;
                }
                finally { aggregate.EndCall(); }
            }

            internal void AbandonOwnedMarker() => Marker?.Abandon();

            public void Dispose()
            {
                IDisposable? held;
                bool unknown;
                lock (aggregate.Gate)
                {
                    if (Closed)
                    {
                        return;
                    }

                    Closed = true;
                    held = reference;
                    reference = null;
                    unknown = !Proven;
                }
                var failures = new List<Exception>();
                try
                {
                    if (unknown)
                    {
                        aggregate.RequestHandoff();
                    }
                    else
                    {
                        Marker?.Dispose();
                    }
                }
                catch (Exception failure) { failures.Add(failure); aggregate.RetainFailure(held); }
                try
                {
                    held?.Dispose();
                }
                catch (Exception failure) { failures.Add(failure); }
                if (failures.Count != 0)
                {
                    var failure = new AggregateException("Native consumer marker and CPU reference cleanup failed.", failures);
                    aggregate.Fail(failure, held);
                    throw failure;
                }
            }
        }
        internal sealed class Aggregate(ColorFrameInfo header, DirectXFramePayload payload, IColorFrame[] inputs, IDirectXFrameNativeStorage? storage, IFrameUseFactory factory) : IRetirementHandoff
        {
            internal Action? ScopeCurrent;
            internal Action? CompleteQueuedRoot;
            private readonly IDisposable nativeUse = payload.Owner.RetainUse();
            internal IFrameUseFactory UseFactory { get; } = factory;
            private static readonly object retentionGate = new();
            private static readonly HashSet<Aggregate> retained = [];
            internal readonly object Gate = new();
            private readonly HashSet<Consumer> consumers = [];
            private readonly List<IDisposable> failedReferences = [];
            internal int calls;
            internal bool closed;
            private bool retired, unknown, started, cancelledAcquisition;
            internal bool Accepted;
            internal DirectXValidatedSurface? ValidatedSurface;
            internal DirectXValidatedGraph? ValidatedGraph;
            internal bool ReplayStableGraph;
            internal bool IndependentWorkingPixels;
            internal Func<bool>? VideoPublicationCurrent;
            internal VideoPlacement? Placement;
            internal bool HasPlacementImage;
            internal DirectXCstOwnedGraph? CstOwnedGraph;
            internal ColorFrameInfo Info { get; } = header;
            internal DirectXFramePayload Payload { get; } = payload;
            internal IFrameUseOwner Owner = null!;
            internal readonly TaskCompletionSource Cpu = new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal readonly TaskCompletionSource NativeCommit = new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal readonly TaskCompletionSource Cleanup = new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal bool RequiresHandoff
            {
                get
                {
                    lock (Gate)
                    {
                        return unknown || Cleanup.Task.IsFaulted || NativeCommit.Task.IsFaulted;
                    }
                }
            }
            public Task CpuClosure => Cpu.Task;
            public Task HandoffCompletion => NativeCommit.Task;
            internal void CancelAcquisition()
            {
                lock (Gate)
                {
                    cancelledAcquisition = true;
                    closed = true;
                }
                nativeUse.Dispose();
            }
            internal bool TryAccept()
            {
                lock (Gate)
                {
                    if (closed || cancelledAcquisition)
                    {
                        return false;
                    }

                    Accepted = true;
                    return true;
                }
            }
            internal IDisposable Retain()
            {
                lock (Gate)
                {
                    ObjectDisposedException.ThrowIf(closed, this);
                    return Owner.Retain();
                }
            }
            internal bool IsIssuedBy(DirectXFrameIdentityOwner identity, ID2D1DeviceContext context)
            {
                ScopeCurrent?.Invoke();
                return IsPayloadIssuedBy(identity, context);
            }
            internal bool IsPayloadIssuedBy(DirectXFrameIdentityOwner identity, ID2D1DeviceContext context)
            {
                lock (Gate)
                {
                    return !closed && ReferenceEquals(Payload.Owner, identity) && Payload.IsCurrent(context);
                }
            }
            internal Consumer RegisterConsumer(DirectXCompletionMarker ownedMarker)
            {
                ArgumentNullException.ThrowIfNull(ownedMarker);
                if (ownedMarker.Stamp != Info.Context || ownedMarker.Poll(Info.Context) != CompositeFrameStatus.Busy || ownedMarker.MarkerEnqueues != 0)
                {
                    throw new InvalidOperationException("Native output consumer requires a fresh matching marker.");
                }

                return Register(ownedMarker);
            }

            internal Consumer RegisterRetirementConsumer() => Register(ownedMarker: null);

            private Consumer Register(DirectXCompletionMarker? ownedMarker)
            {
                lock (Gate)
                {
                    ObjectDisposedException.ThrowIf(closed, this);
                    var consumer = new Consumer(this, Owner.Retain(), ownedMarker);
                    consumers.Add(consumer);
                    return consumer;
                }
            }
            internal void RequireQueuedRootCompletion()
            {
                if (CompleteQueuedRoot is not { } complete)
                {
                    return;
                }
                lock (Gate)
                {
                    ObjectDisposedException.ThrowIf(closed, this);
                    calls++;
                }
                try { complete(); }
                catch (Exception failure)
                {
                    try { RequestHandoff(); }
                    catch (Exception cleanup) { throw new AggregateException(failure, cleanup); }
                    throw;
                }
                finally { EndCall(); }
            }
            internal void BeginCall(Consumer consumer)
            {
                lock (Gate)
                {
                    ObjectDisposedException.ThrowIf(closed, this);
                    if (!consumers.Contains(consumer) || consumer.Closed || consumer.GraphClosed || consumer.Proven)
                    {
                        throw new InvalidOperationException("Native consumer is foreign or its fixed watermark has closed evaluation.");
                    }

                    calls++;
                }
            }
            internal void EndCall()
            {
                lock (Gate)
                {
                    calls--;
                }

                TryFinish();
            }
            internal bool MarkProven(Consumer consumer)
            {
                lock (Gate)
                {
                    if (closed)
                    {
                        return false;
                    }

                    if (!consumers.Contains(consumer) || consumer.Closed)
                    {
                        throw new InvalidOperationException("Foreign or closed native consumer proof.");
                    }

                    consumer.Proven = true;
                    return true;
                }
            }
            internal void Retired()
            {
                lock (Gate)
                {
                    retired = true;
                }
                TryFinish();
            }
            public void RequestHandoff()
            {
                lock (Gate)
                {
                    if (closed)
                    {
                        return;
                    }

                    unknown = true;
                    closed = true;
                }
                if (!Accepted)
                {
                    return;
                }

                lock (retentionGate)
                {
                    retained.Add(this);
                }

                if (Accepted)
                {
                    Owner.Abandon(CompletionUnknownReason.CompletionUnknown);
                }

                TryFinish();
            }
            private void TryFinish()
            {
                bool isolate;
                lock (Gate)
                {
                    if (started || cancelledAcquisition || !Accepted || calls != 0)
                    {
                        return;
                    }

                    isolate = unknown;
                    if (!isolate && (!retired || consumers.Any(value => !value.Proven)))
                    {
                        return;
                    }

                    started = true;
                    closed = true;
                }
                try
                {
                    var failures = new List<Exception>();
                    if (isolate)
                    {
                        foreach (var consumer in consumers)
                        {
                            Try(consumer.AbandonOwnedMarker, failures);
                        }

                        Try(Payload.Isolate, failures);
                        if (storage is not null)
                        {
                            Try(storage.Isolate, failures);
                        }
                    }
                    else
                    {
                        Try(Payload.Dispose, failures);
                        if (failures.Count != 0 && storage is IDirectXFrameMemoryAccounting accounting)
                        {
                            accounting.NativeReturnFailed();
                        }

                        if (storage is not null)
                        {
                            Try(storage.Dispose, failures);
                        }
                    }
                    if (failures.Count != 0)
                    {
                        throw new AggregateException("Native output storage retirement failed.", failures);
                    }

                    Cpu.TrySetResult();
                    NativeCommit.TrySetResult();
                    if (isolate)
                    {
                        _ = CleanupUnknownAsync();
                    }
                    else
                    {
                        ReleaseInputs();
                        nativeUse.Dispose();
                        Cleanup.TrySetResult();
                    }
                }
                catch (Exception failure) { Fail(failure); throw; }
            }
            private static void Try(Action action, List<Exception> failures)
            {
                try
                {
                    action();
                }
                catch (Exception failure) { failures.Add(failure); }
            }
            private async Task CleanupUnknownAsync()
            {
                try
                {
                    var failures = new List<Exception>();
                    foreach (var input in inputs)
                    {
                        try
                        {
                            ((IRetirementHandoff)input).RequestHandoff();
                        }
                        catch (Exception failure) { failures.Add(failure); }
                    }
                    var proofs = inputs.SelectMany(input => new[] { ((IRetirementHandoff)input).CpuClosure, ((IRetirementHandoff)input).HandoffCompletion }).ToArray();
                    if (failures.Count == 0)
                    {
                        try
                        {
                            await Task.WhenAll(proofs).ConfigureAwait(false);
                        }
                        catch { /* 元の失敗や取り消しの原因を、後続の処理で一件ずつ集める。 */ }
                    }
                    foreach (var proof in proofs)
                    {
                        if (!proof.IsCompleted)
                        {
                            continue; // Request が失敗しても、開始されていない上流処理の終了は待てない。
                        }

                        try
                        {
                            proof.GetAwaiter().GetResult();
                        }
                        catch (Exception failure) { failures.Add(failure); }
                    }
                    if (failures.Count != 0)
                    {
                        throw new AggregateException("Upstream native output handoff failed.", failures);
                    }

                    ReleaseInputs();
                    nativeUse.Dispose();
                    Cleanup.TrySetResult();
                    lock (retentionGate)
                    {
                        retained.Remove(this);
                    }
                }
                catch (Exception failure) { Fail(failure); }
            }
            private void ReleaseInputs()
            {
                var failures = new List<Exception>();
                foreach (var input in inputs)
                {
                    try
                    {
                        input.Dispose();
                    }
                    catch (Exception failure) { failures.Add(failure); }
                }
                if (failures.Count != 0)
                {
                    throw new AggregateException("Native output input release failed.", failures);
                }
            }
            internal void Fail(Exception failure, IDisposable? failedReference = null)
            {
                RetainFailure(failedReference);
                Cpu.TrySetException(failure);
                NativeCommit.TrySetException(failure);
                Cleanup.TrySetException(failure);
            }
            internal void RetainFailure(IDisposable? failedReference)
            {
                lock (Gate)
                {
                    closed = true;
                    started = true;
                    if (failedReference is not null)
                    {
                        failedReferences.Add(failedReference);
                    }
                }
                lock (retentionGate)
                {
                    retained.Add(this);
                }
            }
        }
    }
}
