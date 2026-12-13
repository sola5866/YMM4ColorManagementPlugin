using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.Color;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Direct3D11;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership;

namespace YMM4ColorManagementPlugin.Integration.Sources.TimelineInputs
{
    /// <summary>最初に取得したネイティブの描画グラフを保持します。共有コンテキストの識別子は呼び出し側から借用し、
    /// ここでは画素参照、出力元、入力参照だけを所有します。</summary>
    internal sealed class NativeSourceFrameInput : IDisposable
    {
        private static readonly object retentionGate = new();
        private static readonly HashSet<NativeSourceFrameInput> retained = [];
        private readonly object gate = new();
        private readonly DirectXFramePayload payload;
        private readonly DirectXRawGraphProducer producer;
        private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool closing;
        internal static Action<string>? BeforeReturnForTests;
        internal DirectXFrameInputLease Input
        {
            get;
        }
        internal Task Completion => completion.Task;
        private NativeSourceFrameInput(DirectXFramePayload payload, DirectXRawGraphProducer producer, DirectXFrameInputLease input)
        {
            this.payload = payload;
            this.producer = producer;
            Input = input;
        }
        internal static NativeSourceFrameInput Acquire(DirectXFrameIdentityOwner identity, ID2D1DeviceContext context,
            FrameStamp frame, BindingStamp binding, PixelEncoding description, ColorEncoding encoding,
            ID2D1Image image, ID2D1Image layout, string provenance, RgbColorSemantics? rgb = null, RgbColorDescription? color = null, FrameBounds? emptyGraphBounds = null)
        {
            ValidateSource(identity, context, image, layout);
            var (drawing, layoutRect) = FrameRasterGeometry.ReadImageBounds(context, image, layout);
            // 明示的に空と確認したグラフには Direct2D の描画範囲がない。
            // その透明画面の論理範囲は、内部のキャプチャー呼び出し側だけが指定できる。
            if (emptyGraphBounds is { } canvas && FrameRasterGeometry.IsEmpty(drawing) && FrameRasterGeometry.IsEmpty(layoutRect))
            {
                if (!canvas.IsValid || rgb is null)
                {
                    throw new ArgumentException("Invalid empty RGB graph canvas");
                }

                drawing = layoutRect = canvas;
                provenance = "native-empty-rgb-canvas-input";
            }
            var geometry = new FrameRasterGeometry(drawing, drawing, layoutRect);
            return AcquireCore(identity, context, frame, binding, description, encoding, image, layout, geometry, provenance, rgb, color);
        }

        /// <summary>現在の更新中に、この画像から取得してキャプチャー面の準備に使った範囲で入力を発行します。</summary>
        internal static NativeSourceFrameInput AcquireRgbCapture(DirectXFrameIdentityOwner identity, ID2D1DeviceContext context,
            FrameStamp frame, BindingStamp binding, PixelEncoding description, ColorEncoding encoding,
            ID2D1Image image, FrameRasterGeometry geometry, string provenance, RgbColorSemantics rgb, RgbColorDescription color)
        {
            ValidateSource(identity, context, image, image);
            return AcquireCore(identity, context, frame, binding, description, encoding, image, image, geometry, provenance, rgb, color);
        }

        private static void ValidateSource(DirectXFrameIdentityOwner identity, ID2D1DeviceContext context, ID2D1Image image, ID2D1Image layout)
        {
            ArgumentNullException.ThrowIfNull(identity);
            ArgumentNullException.ThrowIfNull(context);
            ArgumentNullException.ThrowIfNull(image);
            ArgumentNullException.ThrowIfNull(layout);
            if (!identity.IsCurrent(context))
            {
                throw new InvalidOperationException("Initial source context is stale.");
            }
        }

        private static NativeSourceFrameInput AcquireCore(DirectXFrameIdentityOwner identity, ID2D1DeviceContext context,
            FrameStamp frame, BindingStamp binding, PixelEncoding description, ColorEncoding encoding, ID2D1Image image, ID2D1Image layout,
            FrameRasterGeometry geometry, string provenance, RgbColorSemantics? rgb, RgbColorDescription? color)
        {
            var acquisition = new Acquisition();
            try
            {
                acquisition.Payload = identity.Issue(image, layout);
                var header = rgb is not null ? new ColorFrameInfo(rgb, frame, binding, identity.Stamp, acquisition.Payload.Resource, FrameStage.SourceRgb, description,
                    PixelFormat.Rgba32Float, FrameStorageKind.DeferredGraph, DrawPrecision.Float32, null, true, false, false,
                    geometry.SemanticBounds, geometry.DrawingBounds, geometry.LayoutBounds, geometry.RasterBounds,
                    new(geometry.StorageWidth, geometry.StorageHeight), provenance, pixelEncoding: encoding, color: color) :
                    new ColorFrameInfo(frame, binding, identity.Stamp, acquisition.Payload.Resource, FrameStage.DecodedSourceRgb, description,
                    PixelFormat.Rgba16Float, FrameStorageKind.DeferredGraph, DrawPrecision.Float16, null, true, false, false,
                    geometry.SemanticBounds, geometry.DrawingBounds, geometry.LayoutBounds, geometry.RasterBounds,
                    new(geometry.StorageWidth, geometry.StorageHeight), provenance, pixelEncoding: encoding);
                acquisition.Producer = DirectXRawGraphProducer.Acquire(header, acquisition.Payload, context);
                acquisition.Input = DirectXFrameInputLease.Acquire(acquisition.Producer, acquisition.Payload, context);
                return new(acquisition.Payload, acquisition.Producer, acquisition.Input);
            }
            catch (Exception original)
            {
                var failure = acquisition.Rollback(original);
                if (ReferenceEquals(failure, original))
                {
                    throw;
                }

                throw failure;
            }
        }
        private sealed class Acquisition
        {
            private static readonly object failureGate = new();
            private static readonly HashSet<Acquisition> failed = [];
            internal DirectXFramePayload? Payload;
            internal DirectXRawGraphProducer? Producer;
            internal DirectXFrameInputLease? Input;
            internal Exception Rollback(Exception original)
            {
                lock (failureGate)
                {
                    failed.Add(this);
                }

                var failures = new List<Exception>() { original };
                foreach (var cleanup in new Action[] { () => Producer?.CloseCpu(), () => Input?.Dispose(), () => Producer?.Dispose() })
                {
                    try
                    {
                        cleanup();
                    }
                    catch (Exception error) { failures.Add(error); }
                }

                if (Input is not null && !Input.HandoffCompletion.IsCompletedSuccessfully)
                {
                    failures.Add(new InvalidOperationException("Partial native input retirement is not proven."));
                    return new AggregateException("Initial source acquisition failed.", failures);
                }
                try
                {
                    Payload?.Dispose();
                    Payload = null;
                }
                catch (Exception error) { failures.Add(error); }
                if (failures.Count == 1)
                {
                    lock (failureGate)
                    {
                        failed.Remove(this);
                    }

                    return original;
                }
                return new AggregateException("Initial source acquisition failed.", failures);
            }
        }
        public void Dispose()
        {
            lock (gate)
            {
                if (closing)
                {
                    return;
                }

                closing = true;
            }
            lock (retentionGate)
            {
                retained.Add(this);
            }

            var failures = new List<Exception>();
            foreach (var (phase, cleanup) in new (string, Action)[] { ("producer-close", producer.CloseCpu), ("input-return", Input.Dispose), ("producer-return", producer.Dispose) })
            {
                try
                {
                    BeforeReturnForTests?.Invoke(phase);
                    cleanup();
                }
                catch (Exception error) { failures.Add(error); }
            }

            var synchronousErrors = failures.ToArray();
            var synchronousFailure = synchronousErrors.Length == 0 ? null : new AggregateException("Initial source CPU/reference closure failed.", synchronousErrors);
            if (synchronousFailure is not null)
            {
                completion.TrySetException(synchronousFailure);
            }

            _ = CompleteAsync(synchronousErrors);
            if (synchronousFailure is not null)
            {
                throw synchronousFailure;
            }
        }
        private async Task CompleteAsync(Exception[] synchronousErrors)
        {
            var failures = new List<Exception>(synchronousErrors);
            // 入力参照を独立して複製した側が利用を終えるまで、画素への参照を保持する。
            // その終了の証明で許されるのはネイティブ参照の解放までで、GPU 資源の再利用は許されない。
            try
            {
                await Input.HandoffCompletion.ConfigureAwait(false);
            }
            catch (Exception error) { failures.Add(error); }
            if (failures.Count != 0)
            {
                completion.TrySetException(new AggregateException(failures));
                return;
            }
            try
            {
                BeforeReturnForTests?.Invoke("payload-return");
                payload.Dispose();
                completion.TrySetResult();
                lock (retentionGate)
                {
                    retained.Remove(this);
                }
            }
            catch (Exception error) { completion.TrySetException(error); }
        }
    }
}
