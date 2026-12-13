using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.Bindings;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Direct3D11;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership
{
    internal sealed partial class DirectXTransformOutputLease
    {
        // 完了済みの内部 FP32 スナップショットだけから取り込む。
        // 保持中の画素は移動、再評価、変更せず、新しい利用の所有者を発行する。
        internal DirectXTransformOutputLease? TryReissueCompletedWorkingSnapshot(DirectXFrameIdentityOwner identity,
            ID2D1DeviceContext context, FrameStamp frame, BindingStamp binding)
            => TryReissueCompletedRgbSnapshot(identity, context, frame, binding, FrameStage.WorkingRgb,
                "native-static-working-composite-reuse");

        internal DirectXTransformOutputLease? TryReissueCompletedEffectSnapshot(DirectXFrameIdentityOwner identity,
            ID2D1DeviceContext context, FrameStamp frame, BindingStamp binding)
            => TryReissueCompletedRgbSnapshot(identity, context, frame, binding, FrameStage.ProcessedRgb,
                "native-static-effect-reuse");

        private DirectXTransformOutputLease? TryReissueCompletedRgbSnapshot(DirectXFrameIdentityOwner identity,
            ID2D1DeviceContext context, FrameStamp frame, BindingStamp binding, FrameStage stage, string provenance)
        {
            var frozen = Info;
            if (!aggregate.ReplayStableGraph || IsUpdateGraph || !IsIssuedBy(identity, context)
                || frozen.RgbSemantics is not { } semantics || frozen.Stage != stage
                || frozen.PixelFormat != PixelFormat.Rgba32Float || frozen.Precision != DrawPrecision.Float32
                || frame.Domain != ExecutionDomain.Preview || frame.Root != frozen.Frame.Root || frame.Source != frozen.Frame.Source)
            {
                return null;
            }

            var image = aggregate.Payload.Image;
            var retained = Retain();
            try
            {
                return CreateCore(identity, context, image, aggregate.Payload.Layout, resource => new ColorFrameInfo(semantics,
                    frame, binding, identity.Stamp, resource, frozen.Stage, frozen.Encoding, frozen.PixelFormat,
                    frozen.Transport, frozen.Precision, frozen.SurfaceFormat, frozen.IsPremultiplied, false, false,
                    frozen.SemanticBounds, frozen.DrawingBounds, frozen.LayoutBounds, frozen.RasterBounds, frozen.Storage,
                    provenance, frozen.Metadata, pixelEncoding: frozen.PixelEncoding,
                    color: frozen.ColorOrNull), aggregate.UseFactory, [retained], null,
                    GetValidatedSurface(context, frozen, image), null, replayStableGraph: true);
            }
            catch
            {
                retained.Dispose();
                throw;
            }
        }

        // 同じ更新内の内部受け渡し専用。呼び出し側は、完了済みのアイテム出力と
        // 対応する親の受付を照合する。公開画像の保証やワーカーでの評価権限は
        // 合成スレッドに引き継がない。
        internal DirectXTransformOutputLease ImportCompletedItemGraph(ID2D1DeviceContext sourceContext,
            ColorFrameInfo frozen, IFrameReadTicket read, FrameStamp admittedRoot,
            DirectXFrameIdentityOwner identity, ID2D1DeviceContext context, IFrameUpdateReadAuthority destination,
            IFrameUseFactory factory, Action requirePublishedItem)
        {
            using var held = (DirectXTransformOutputLease)Retain();
            var sourceIdentity = held.RequireProducerIdentity(sourceContext, frozen);
            Check();
            if (sourceIdentity.NativeD2dDeviceIdentity != identity.NativeD2dDeviceIdentity
                || sourceIdentity.Stamp.DeviceId != identity.Stamp.DeviceId || sourceIdentity.Stamp.QueueId != identity.Stamp.QueueId
                || sourceContext.NativePointer == context.NativePointer || frozen.Context == identity.Stamp || frozen.Frame.Source == admittedRoot.Source
                || frozen.Frame.Root != admittedRoot.Root || frozen.Frame.Domain != admittedRoot.Domain
                || frozen.Frame.UpdateSequence != admittedRoot.UpdateSequence
                || admittedRoot.Domain is not (ExecutionDomain.Preview or ExecutionDomain.Export)
                || !RgbFrameContract.IsStage(frozen.Stage) || frozen.RgbSemantics is null
                || frozen.PixelFormat != PixelFormat.Rgba32Float || frozen.Precision != DrawPrecision.Float32)
            {
                throw new InvalidOperationException("Item graph does not match its admitted root/device/queue/RGB contract.");
            }

            var image = aggregate.Payload.Image;
            var layout = aggregate.Payload.Layout;
            var (drawing, layoutBounds) = FrameRasterGeometry.ReadImageBounds(context, image, layout);
            if (drawing != frozen.DrawingBounds || layoutBounds != frozen.LayoutBounds)
            {
                throw new InvalidOperationException("Item graph geometry changed across contexts.");
            }

            IColorFrame? owned = held.Retain();
            DirectXTransformOutputLease? imported = null;
            try
            {
                imported = CreateCore(identity, context, image, layout, resource => new ColorFrameInfo(frozen.RgbSemantics,
                    admittedRoot, frozen.Binding, identity.Stamp, resource, frozen.Stage, frozen.Encoding,
                    PixelFormat.Rgba32Float, FrameStorageKind.DeferredGraph, DrawPrecision.Float32, null,
                    frozen.IsPremultiplied, false, false, frozen.SemanticBounds, frozen.DrawingBounds, frozen.LayoutBounds,
                    frozen.RasterBounds, frozen.Storage, "native-item-composition-transfer", frozen.Metadata, frozen.Effect,
                    frozen.PixelEncoding, color: frozen.ColorOrNull), factory, [owned], null, null, null);
                owned = null;
                Check();
                var result = imported;
                imported = null;
                return result;
            }
            catch (Exception failure)
            {
                var errors = new List<Exception> { failure };
                try
                {
                    imported?.Dispose();
                }
                catch (Exception cleanup) { errors.Add(cleanup); }
                try
                {
                    owned?.Dispose();
                }
                catch (Exception cleanup) { errors.Add(cleanup); }
                if (errors.Count > 1)
                {
                    throw new AggregateException("Item graph transfer and return failed.", errors);
                }

                throw;
            }
            void Check()
            {
                requirePublishedItem();
                identity.RequireHealthyDevice(context);
                sourceIdentity.RequireHealthyDevice(sourceContext);
                if (IsUpdateGraph || !aggregate.Accepted || aggregate.closed || !FrameBorrow.Matches(frozen, held.Info)
                    || !aggregate.Owner.IsReadTicketOpen(read) || !destination.IsCurrent || destination.Frame != admittedRoot
                    || destination.Context != identity.Stamp || !identity.IsCurrent(context))
                {
                    throw new InvalidOperationException("Completed item read or parent Update authority changed.");
                }

                requirePublishedItem();
            }
        }
    }
}
