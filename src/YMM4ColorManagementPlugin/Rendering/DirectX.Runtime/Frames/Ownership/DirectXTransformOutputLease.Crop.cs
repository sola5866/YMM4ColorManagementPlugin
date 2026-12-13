using System.Numerics;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Retirement;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Direct3D11;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership
{
    internal sealed partial class DirectXTransformOutputLease
    {
        internal static Action<string>? FrozenCropProbeForTests;
        // GPU コマンドは発行しない。設定を変更しない専用の Crop が、
        // 対象の完了済み画像だけを読み取る。一般のグラフと出力元の受付条件は変わらない。
        internal DirectXTransformOutputLease? TryCreateFrozenCrop(ID2D1DeviceContext context, Vector4 rectangle, BorderMode border,
            BufferPrecision precision, bool cached, FrameBounds expectedBounds)
        {
            using var held = (DirectXTransformOutputLease)Retain();
            var frozen = held.Info;
            if (!expectedBounds.IsValid || FrameRasterGeometry.IsEmpty(expectedBounds) || IsUpdateGraph || frozen.Stage != FrameStage.WorkingRgb || frozen.RgbSemantics is null || frozen.PixelFormat != PixelFormat.Rgba32Float
                || frozen.Precision != DrawPrecision.Float32 || !HasReplayStableGraph(context, frozen, aggregate.Payload.Image, unconditionalOnly: true))
            {
                return null;
            }

            var identity = RequireProducerIdentity(context, frozen);
            FrozenCropStorage? storage = null;
            IColorFrame? input = null;
            DirectXTransformOutputLease? output = null;
            try
            {
                storage = new(new Vortice.Direct2D1.Effects.Crop(context));
                FrozenCropProbeForTests?.Invoke("effect");
                var crop = storage.Effect!;
                crop.Rectangle = rectangle;
                crop.BorderMode = border;
                crop.Cached = cached;
                crop.SetValue((int)Property.Precision, precision);
                crop.SetInput(0, aggregate.Payload.Image, true);
                using (var graph = crop.Output)
                {
                    var actual = context.GetImageLocalBounds(graph);
                    var bounds = new FrameBounds(actual.Left, actual.Top, actual.Right, actual.Bottom);
                    if (bounds != expectedBounds)
                    {
                        throw new InvalidOperationException("Frozen crop differs from the native crop geometry.");
                    }

                    var geometry = new FrameRasterGeometry(bounds, bounds, bounds);
                    FrozenCropProbeForTests?.Invoke("configured");
                    input = Retain();
                    output = CreateCore(identity, context, graph, graph, resource => new ColorFrameInfo(frozen.RgbSemantics, frozen.Frame, frozen.Binding, frozen.Context, resource,
                        frozen.Stage, frozen.Encoding, frozen.PixelFormat, FrameStorageKind.DeferredGraph, frozen.Precision, null, frozen.IsPremultiplied, false, false,
                        bounds, bounds, bounds, geometry.RasterBounds, new(geometry.StorageWidth, geometry.StorageHeight), "native-frozen-crop-input", frozen.Metadata,
                        frozen.Effect, frozen.PixelEncoding, color: frozen.ColorOrNull), aggregate.UseFactory, [input], storage, null, null, replayStableGraph: true);
                    input = null;
                    storage = null;
                } // この処理がまだ出力を所有している間に、一時 COM 参照を返却する。
                FrozenCropProbeForTests?.Invoke("graph-return");
                FrozenCropProbeForTests?.Invoke("published");
                if (!HasReplayStableGraph(context, frozen, aggregate.Payload.Image, unconditionalOnly: true))
                {
                    throw new InvalidOperationException("Frozen crop source changed during construction.");
                }

                var result = output;
                output = null;
                return result;
            }
            catch (Exception primary)
            {
                var errors = new List<Exception> { primary };
                foreach (var resource in new IDisposable?[] { output, storage, input })
                {
                    if (resource is not null)
                    {
                        try
                        {
                            resource.Dispose();
                        }
                        catch (Exception cleanup) { errors.Add(cleanup); aggregate.Fail(cleanup, resource); }
                    }
                }

                if (errors.Count > 1)
                {
                    throw new AggregateException("Frozen crop construction and cleanup failed.", errors);
                }

                throw;
            }
        }
        private sealed class FrozenCropStorage(Vortice.Direct2D1.Effects.Crop effect) : IDirectXFrameNativeStorage
        {
            internal Vortice.Direct2D1.Effects.Crop? Effect = effect;
            public void Dispose()
            {
                Effect?.Dispose();
                Effect = null;
            }
            public void Isolate()
            {
                if (Effect is { NativePointer: not 0 } live)
                {
                    NativeResourceIsolation.Retain([live]);
                }

                Effect = null;
            }
        }
    }
}
