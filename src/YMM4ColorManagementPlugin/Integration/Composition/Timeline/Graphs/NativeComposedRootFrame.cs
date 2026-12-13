using YMM4ColorManagementPlugin.ColorPipeline.Frames.State;
using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.Color;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.ColorPipeline.Composition;
using YMM4ColorManagementPlugin.ColorPipeline.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Completion;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Direct3D11;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership;

namespace YMM4ColorManagementPlugin.Integration.Composition.Timeline.Graphs
{
    /// <summary>完成した Canonical のネイティブ描画グラフと、その更新で確定した子の参照を取り込みます。
    /// フレームは Pipeline が所有し、ネイティブ入力の取得は Draw まで遅らせます。</summary>
    internal static class NativeComposedRootFrame
    {
        internal static Action<FrameStamp, string, nint, FrameBounds>? BoundsQueriedForTests;

        internal readonly record struct ObservedBounds(FrameExecutionToken Update, nint Context, nint Image, FrameBounds Value)
        {
            internal FrameBounds For(FrameExecutionToken update, ID2D1DeviceContext context, ID2D1Image graph, ID2D1Image layout)
            {
                if (!ReferenceEquals(Update, update) || Context == 0 || Context != context.NativePointer ||
                    Image == 0 || Image != graph.NativePointer || Image != layout.NativePointer)
                {
                    throw new InvalidOperationException("Observed native root bounds require the same update, context and graph.");
                }

                return Value;
            }
        }

        internal static ObservedBounds ObserveBounds(FrameExecutionToken token, ID2D1DeviceContext context, ID2D1Image graph, string provider)
        {
            var native = context.GetImageLocalBounds(graph);
            var bounds = new FrameBounds(native.Left, native.Top, native.Right, native.Bottom);
            BoundsQueriedForTests?.Invoke(token.Frame, provider, graph.NativePointer, bounds);
            return new(token, context.NativePointer, graph.NativePointer, bounds);
        }

        internal static DirectXTransformOutputLease Acquire(FrameStateOwner frames, FrameSourceHandle source, FrameExecutionToken token,
            DirectXFrameIdentityOwner identity, ID2D1DeviceContext context, BindingStamp binding, ID2D1Image graph, ID2D1Image layout,
            IReadOnlyList<(IFrameUse Use, ColorFrameInfo Info)> children, DirectXCompletionMarker producerProof, TimelineFrameBounds? emptyCanvas = null,
            EffectColorDescription? working = null, IColorDefinitionView? workingDefinitions = null, IDirectXFrameNativeStorage? ownedStorage = null, IReadOnlyList<(IFrameUse Use, ColorFrameInfo Info)>? graphInputs = null,
            FrameStage rgbStage = FrameStage.WorkingRgb, ObservedBounds? observedBounds = null)
        {
            var pendingStorage = ownedStorage;
            try
            {
                return AcquireCore(frames, source, token, identity, context, binding, graph, layout, children, producerProof, emptyCanvas, working, workingDefinitions, ref pendingStorage, graphInputs: graphInputs, rgbStage: rgbStage, observedBounds: observedBounds);
            }
            catch (Exception failure)
            {
                if (pendingStorage is not null)
                {
                    try
                    {
                        ReturnUntransferredStorage(pendingStorage, producerProof, identity?.Stamp ?? default);
                    }
                    catch (Exception cleanup) { throw new AggregateException("Root admission and native effect return failed.", failure, cleanup); }
                }
                throw;
            }
        }
        internal static DirectXTransformOutputLease AcquireForUpdateGraph(FrameStateOwner frames, FrameSourceHandle source, FrameExecutionToken token,
            DirectXFrameIdentityOwner identity, ID2D1DeviceContext context, BindingStamp binding, ID2D1Image graph,
            IReadOnlyList<(IFrameUse Use, ColorFrameInfo Info)> children, TimelineFrameBounds canvas,
            EffectColorDescription working, IColorDefinitionView definitions, Action requireCurrent, IDirectXFrameNativeStorage? ownedStorage = null, IReadOnlyList<(IFrameUse Use, ColorFrameInfo Info)>? graphInputs = null, ObservedBounds? observedBounds = null)
        {
            var pending = ownedStorage;
            try
            {
                return AcquireCore(frames, source, token, identity, context, binding, graph, graph, children, null, canvas, working, definitions, ref pending,
                frames.AcquireUpdateReadAuthority(source, token), requireCurrent, graphInputs, observedBounds: observedBounds);
            }
            catch (Exception failure)
            {
                try
                {
                    if (pending is not null)
                    {
                        ReturnUntransferredStorage(pending, null, identity?.Stamp ?? default);
                    }
                }
                catch (Exception cleanup) { throw new AggregateException("Update graph admission and native storage return failed.", failure, cleanup); }
                throw;
            }
        }
        private static DirectXTransformOutputLease AcquireCore(FrameStateOwner frames, FrameSourceHandle source, FrameExecutionToken token,
            DirectXFrameIdentityOwner identity, ID2D1DeviceContext context, BindingStamp binding, ID2D1Image graph, ID2D1Image layout,
            IReadOnlyList<(IFrameUse Use, ColorFrameInfo Info)> children, DirectXCompletionMarker? producerProof, TimelineFrameBounds? emptyCanvas,
            EffectColorDescription? working, IColorDefinitionView? workingDefinitions, ref IDirectXFrameNativeStorage? pendingStorage, IFrameUpdateReadAuthority? updateAuthority = null, Action? requireScopeCurrent = null, IReadOnlyList<(IFrameUse Use, ColorFrameInfo Info)>? graphInputs = null,
            FrameStage rgbStage = FrameStage.WorkingRgb, ObservedBounds? observedBounds = null)
        {
            ArgumentNullException.ThrowIfNull(frames);
            ArgumentNullException.ThrowIfNull(source);
            ArgumentNullException.ThrowIfNull(token);
            ArgumentNullException.ThrowIfNull(identity);
            ArgumentNullException.ThrowIfNull(context);
            ArgumentNullException.ThrowIfNull(graph);
            ArgumentNullException.ThrowIfNull(layout);
            ArgumentNullException.ThrowIfNull(children);
            if (updateAuthority is null)
            {
                ArgumentNullException.ThrowIfNull(producerProof);
            }

            if (!frames.IsCurrent(source, token) || token.Context != identity.Stamp || !identity.IsCurrent(context))
            {
                throw new InvalidOperationException("Completed root requires its exact open native Update.");
            }

            FrameBounds bounds;
            FrameBounds layoutRect;
            if (observedBounds is { } observed)
            {
                bounds = layoutRect = observed.For(token, context, graph, layout);
            }
            else
            {
                var queried = ObserveBounds(token, context, graph, binding.ProviderId);
                bounds = queried.Value;
                layoutRect = queried.Image != 0 && queried.Image == layout.NativePointer
                    ? bounds
                    : ObserveBounds(token, context, layout, binding.ProviderId).Value;
            }
            var empty = false;
            // 描画する子要素がない透明なタイムラインには、Direct2D 上の描画範囲がない。
            // 論理上は VideoInfo で指定された大きさの画面を持つ。
            // 呼び出し側が空のグラフを確認している場合に限り、その大きさを使用する。
            // 不正な範囲や空でない範囲は、通常どおり厳密に幾何情報を検証する。
            if (bounds == default && layoutRect == default && children.Count == 0 && emptyCanvas is { } canvas)
            {
                if (!canvas.IsValid)
                {
                    throw new ArgumentException("Empty native root requires its positive Timeline canvas.", nameof(emptyCanvas));
                }

                var crop = canvas.CropRectangle;
                bounds = new(crop.X, crop.Y, crop.Z, crop.W);
                layoutRect = bounds;
                empty = true;
            }
            var geometry = new FrameRasterGeometry(bounds, bounds, layoutRect);
            var color = working is null ? null : working.FrozenColor ?? RgbFrameDescriptionResolver.Freeze(
                workingDefinitions ?? throw new ArgumentNullException(nameof(workingDefinitions)), working.Encoding, working.Pixels,
                working.RgbSemantics ?? throw new InvalidOperationException("Working root meaning missing"));
            var owned = new List<IColorFrame>(children.Count);
            var uses = new HashSet<IFrameUse>(ReferenceEqualityComparer.Instance);
            DirectXTransformOutputLease? created = null;
            try
            {
                foreach (var child in children)
                {
                    var matches = working is null ? child.Info.Stage == FrameStage.CanonicalWorking && child.Info.PixelEncoding.IsCanonical :
                        child.Info.Stage == FrameStage.WorkingRgb && child.Info.PixelFormat == PixelFormat.Rgba32Float && child.Info.Precision == DrawPrecision.Float32
                        && child.Info.PixelEncoding.Equals(working.Encoding) && child.Info.Encoding == working.Pixels && child.Info.RgbSemantics == working.RgbSemantics;
                    if (!matches || !uses.Add(child.Use))
                    {
                        throw new InvalidOperationException(working is null ? "Completed root requires distinct exact Canonical children." : "Completed root requires distinct exact working RGB32 children.");
                    }

                    using var retained = frames.RetainSharedInput(source, token, child.Use, child.Info);
                    owned.Add(retained.TakeLease());
                    if (updateAuthority is null && owned[^1] is DirectXTransformOutputLease { IsUpdateGraph: true })
                    {
                        throw new InvalidOperationException("Completed root cannot wrap a callback-local graph.");
                    }
                }
                foreach (var input in graphInputs ?? [])
                {
                    var h = input.Info;
                    if (h.Frame != token.Frame || h.Context != identity.Stamp || !RgbFrameContract.IsStage(h.Stage)
                        || h.PixelFormat != PixelFormat.Rgba32Float || h.Precision != DrawPrecision.Float32)
                    {
                        throw new InvalidOperationException("Private Working graph dependency escaped its exact RGB update.");
                    }

                    if (!uses.Add(input.Use))
                    {
                        continue;
                    }

                    using var retained = frames.RetainSharedInput(source, token, input.Use, h);
                    var lease = retained.TakeLease();
                    owned.Add(lease);
                    if (lease is not DirectXTransformOutputLease { IsUpdateGraph: false })
                    {
                        throw new InvalidOperationException("Private Working graph requires a completed internal input dependency.");
                    }
                }
                if (!frames.IsCurrent(source, token))
                {
                    throw new InvalidOperationException("Root Update closed during native graph capture.");
                }

                ColorFrameInfo MakeHeader(ResourceStamp resource) => working is not null ? new ColorFrameInfo(
                    working.RgbSemantics ?? throw new InvalidOperationException("Working root meaning missing"), token.Frame, binding, identity.Stamp, resource,
                    rgbStage, working.Pixels, PixelFormat.Rgba32Float, FrameStorageKind.DeferredGraph, DrawPrecision.Float32, null, true, false, false,
                    bounds, bounds, layoutRect, geometry.RasterBounds, new(geometry.StorageWidth, geometry.StorageHeight), rgbStage == FrameStage.ProcessedRgb ? "native-selected-item-rgb" : empty ? "host-completed-working-empty-root" : "host-completed-working-root", pixelEncoding: working.Encoding, color: color) : new ColorFrameInfo(token.Frame, binding, identity.Stamp, resource,
                    FrameStage.CanonicalWorking, new(ColorPrimaries.Bt2020, ColorTransfer.Linear, ColorMatrix.IdentityRgb, ColorRange.FloatUnbounded, 100, 10000, 100, AlphaMode.Premultiplied, true, true, true),
                    PixelFormat.Rgba16Float, FrameStorageKind.DeferredGraph, DrawPrecision.Float16, null, true, false, false,
                    bounds, bounds, layoutRect, geometry.RasterBounds, new(geometry.StorageWidth, geometry.StorageHeight), empty ? "host-completed-canonical-empty-root" : "host-completed-canonical-root", pixelEncoding: ColorEncoding.Canonical);
                created = updateAuthority is not null
                    ? DirectXTransformOutputLease.CreateForUpdateGraph(identity, context, graph, layout, MakeHeader, PipelineComposition.CreateFrameUseFactory(), owned, updateAuthority, requireScopeCurrent!, pendingStorage)
                    : DirectXTransformOutputLease.Create(identity, context, graph, layout, MakeHeader, PipelineComposition.CreateFrameUseFactory(), producerProof!, owned, pendingStorage);
                pendingStorage = null;
                owned.Clear();
                if (!frames.IsCurrent(source, token) || !identity.IsCurrent(context))
                {
                    throw new InvalidOperationException("Root Update closed during native producer acquisition.");
                }

                var output = created;
                created = null;
                return output;
            }
            catch (Exception failure)
            {
                var errors = new List<Exception> { failure };
                if (created is not null)
                {
                    try
                    {
                        created.Dispose();
                    }
                    catch (Exception cleanup) { errors.Add(cleanup); RetainFailed(created); }
                }

                foreach (var reference in owned)
                {
                    try
                    {
                        reference.Dispose();
                    }
                    catch (Exception cleanup) { errors.Add(cleanup); RetainFailed(reference); }
                }

                if (errors.Count > 1)
                {
                    throw new AggregateException("Completed root acquisition and child return failed.", errors);
                }

                throw;
            }
        }
        internal static void ReturnUntransferredStorage(IDirectXFrameNativeStorage storage, DirectXCompletionMarker? producer, ExecutionContextStamp context)
        {
            var completed = false;
            Exception? probeFailure = null;
            if (producer is not null && context.IsValid)
            {
                try
                {
                    completed = producer.Poll(context) == CompositeFrameStatus.Success;
                }
                catch (Exception error) { probeFailure = error; }
            }

            try
            {
                if (completed)
                {
                    storage.Dispose();
                }
                else
                {
                    storage.Isolate();
                }
            }
            catch (Exception cleanup) { RetainFailed(storage); if (probeFailure is not null) { throw new AggregateException(probeFailure, cleanup); } throw; }
            if (probeFailure is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(probeFailure).Throw();
            }
        }
        private static readonly object failureGate = new();
        private static readonly HashSet<IDisposable> failedReturns = [];
        private static void RetainFailed(IDisposable reference)
        {
            lock (failureGate)
            {
                failedReturns.Add(reference);
            }
        }
    }
}
