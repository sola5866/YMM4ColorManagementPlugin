using System.Runtime.InteropServices;
using SharpGen.Runtime;
using Vortice.Direct3D11;
using YMM4ColorManagementPlugin.FileWriter.FFmpeg.Execution.Memory;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.OutputProcessing.Gpu.D3D11
{
    /// <summary>確定した SDR・PQ・HLG の GPU 出力を処理します。必要に応じて符号化済み RGB をリサイズし、最終のパック済みプレーンと検証結果だけを読み戻します。</summary>
    internal sealed class GpuOutputProcessor : IDisposable
    {
        internal const string EquivalenceContract = "gpu-output-equivalence-v1";
        internal const string HdrEquivalenceContract = "gpu-hdr-output-equivalence-v1";
        [StructLayout(LayoutKind.Sequential)]
        private readonly record struct Constants(uint Width, uint Height, uint Profile, uint MappingFlags, float White, float Peak, float Knee, float HlgGamma);
        private readonly int width, height;
        private readonly bool pq, hlg, hdr;
        private readonly string storage;
        private readonly Constants constantsValue, packingConstantsValue;
        private readonly GpuEncodedRgbResizeStage? resize;
        private readonly ID3D11Buffer constants;
        private readonly GpuColorTransformStage colorTransform;
        private readonly GpuPackingStage packing;
        private readonly GpuPackedFrameReadback readback;
        private int disposed, terminal, quarantined;
        private IResourceMemoryAllocation? memory;
        private long publishedBytes;
        internal long ColorTransformDispatchCountForTests
        {
            get; private set;
        }
        internal uint LastValidationValueForTests => readback.LastValidationValue;
        internal bool TerminalForTests => Volatile.Read(ref terminal) != 0;
        internal bool QuarantinedForTests => Volatile.Read(ref quarantined) != 0;
        internal long PublishedBytesForTests => Volatile.Read(ref publishedBytes);
        internal GpuOutputProcessor(ID3D11Device device, ResolvedOutputImagePlan plan, GpuOutputSupportDecision support,
            Func<ID3D11Device, int, int, object[]> colorFactory, WriterMemoryServices memoryServices)
        {
            ArgumentNullException.ThrowIfNull(plan);
            ArgumentNullException.ThrowIfNull(support);
            if (!support.IsSupported)
            {
                throw new NotSupportedException("The GPU output processor supports resolved RGB/YUV output with encoded RGB resize.");
            }

            var transform = plan.ColorTransform;
            storage = plan.Layout.Storage.PixelFormat;
            width = plan.SourceWidth;
            height = plan.SourceHeight;
            pq = support.Profile == GpuOutputProfile.Pq;
            hlg = support.Profile == GpuOutputProfile.Hlg;
            hdr = pq || hlg;
            // マッピングを受け付けられるかの判定には、GPU 実行と同じ FP32 値を使う。保存済みの double 値は維持する。
            uint mappingFlags = (transform.Tone == "none" ? 1u : 0u) | (transform.Gamut == "none" ? 2u : 0u) | (transform.Tone == "clip" ? 4u : 0u);
            constantsValue = new((uint)width, (uint)height, pq ? 1u : hlg ? 2u : 0u, mappingFlags, (float)transform.White, (float)transform.Peak, (float)transform.Knee, (float)transform.HlgGamma);
            packingConstantsValue = constantsValue with
            {
                Width = (uint)plan.Layout.Width,
                Height = (uint)plan.Layout.Height
            };
            try
            {
                GpuOutputRuntimeCapabilities.Require(device, plan.Layout.SignalBitDepth == 10);
                var layout = plan.Layout;
                var pixelBytes = layout.SignalBitDepth == 10 ? 2 : 1;
                var chromaWidth = layout.Width / (layout.Storage.ChromaSubsampling == "4:4:4" ? 1 : 2);
                var chromaHeight = layout.Height / (layout.Storage.ChromaSubsampling == "4:2:0" ? 2 : 1);
                var planes = checked(((long)layout.Width * layout.Height + 2L * chromaWidth * chromaHeight) * pixelBytes);
                var resized = plan.RequiresResize ? checked((long)layout.Width * layout.Height * 16 + 16L * (layout.Width + layout.Height)) : 0;
                memory = memoryServices.Reserve(checked(planes + resized + Marshal.SizeOf<Constants>()), checked(planes + 4), "writer-packing-resize-readback");
                constants = device.CreateBuffer(new BufferDescription(Marshal.SizeOf<Constants>(), BindFlags.ConstantBuffer));
                colorTransform = new GpuColorTransformStage(device, width, height, support.Profile, transform, colorFactory);
                GpuOutputConstructionTestHooks.Inject("after-color-stage");
                if (plan.RequiresResize)
                {
                    resize = new GpuEncodedRgbResizeStage(device, width, height, plan.Layout.Width, plan.Layout.Height, float32: true, memoryServices: memoryServices);
                    GpuOutputConstructionTestHooks.Inject("after-resize-stage");
                }
                packing = new GpuPackingStage(device, plan.Layout);
                GpuOutputConstructionTestHooks.Inject("after-packing-stage");
                readback = new GpuPackedFrameReadback(device, plan.Layout, memoryServices);
                memory?.Commit();
            }
            catch (GpuOutputCapabilityException error)
            {
                throw PreserveConstructionFailure(error);
            }
            catch (SharpGenException error) when (GpuOutputPipelineFactory.IsPreSubmitCapabilityFailure(error))
            {
                throw PreserveConstructionFailure(new GpuOutputCapabilityException($"gpu-output-resource-creation-failed:0x{error.HResult:X8}", error));
            }
            catch (Exception error)
            {
                if (error is GpuOutputResourceCleanupException)
                {
                    memory?.Isolate();
                }

                throw PreserveConstructionFailure(error);
            }
        }

        internal unsafe byte[] Process(ID3D11DeviceContext context, ID3D11ShaderResourceView source, CancellationToken cancellation, IWriterPipelineStageObserver? timing)
        {
            ObjectDisposedException.ThrowIf(disposed != 0, this);
            if (Volatile.Read(ref terminal) != 0)
            {
                throw new GpuOutputSubmittedException(
                GpuOutputFailureStage.PipelineState, "GPU output processor is terminal and cannot be reused.");
            }

            var submitted = false;
            try
            {
                // 色変換用の定数は共通の色変換段が管理する。このバッファーはパッキング専用。
                timing?.SetWriterHandoff("writer-owned-gpu-output-" + (storage == "p010le" ? "p010" : storage));
                timing?.SetOutputProcessing(storage == "nv12" ? "gpu-compute-nv12" :
                    "gpu-compute-" + (pq ? "pq-" : hlg ? "hlg-" : "sdr-") + (storage == "p010le" ? "p010" : storage));
                timing?.MarkColorTransformStart();
                colorTransform.Dispatch(context, source, constants, ref submitted);
                timing?.MarkColorTransformEnd();
                ColorTransformDispatchCountForTests++;
                var encoded = colorTransform.EncodedView;
                ResizeEncoded(context, timing, encoded);
                context.UpdateSubresource(packingConstantsValue, constants);
                var result = PackAndRead(context, cancellation, timing, encoded);
                Interlocked.Add(ref publishedBytes, result.Length);
                return result;
            }
            catch (GpuOutputSubmittedException) when (submitted)
            {
                Volatile.Write(ref terminal, 1);
                Volatile.Write(ref quarantined, 1);
                throw;
            }
            catch (Exception error) when (submitted)
            {
                Volatile.Write(ref terminal, 1);
                Volatile.Write(ref quarantined, 1);
                throw new GpuOutputSubmittedException(GpuOutputFailureStage.ColorTransform,
                    "Submitted GPU color-transform operation failed and was quarantined.", error);
            }
        }

        private void ResizeEncoded(ID3D11DeviceContext context, IWriterPipelineStageObserver? timing, ID3D11ShaderResourceView? encoded = null)
        {
            if (resize is null)
            {
                return;
            }

            timing?.MarkResizeStart();
            try
            {
                resize.Dispatch(context, encoded ?? colorTransform.EncodedView);
                timing?.MarkResizeEnd();
            }
            catch (Exception error) when (error is not GpuOutputSubmittedException)
            {
                throw new GpuOutputSubmittedException(GpuOutputFailureStage.Resize,
                    "Submitted GPU resize operation failed and was quarantined.", error);
            }
        }

        private unsafe byte[] PackAndRead(ID3D11DeviceContext context, CancellationToken cancellation, IWriterPipelineStageObserver? timing, ID3D11ShaderResourceView? encoded = null)
        {
            timing?.MarkPackStart();
            try
            {
                packing.Dispatch(context, resize?.EncodedView ?? encoded ?? colorTransform.EncodedView, constants);
            }
            catch (Exception error) when (error is not GpuOutputSubmittedException)
            {
                throw new GpuOutputSubmittedException(GpuOutputFailureStage.Packing,
                    "Submitted GPU packing operation failed and was quarantined.", error);
            }
            try
            {
                return readback.SubmitAndRead(context, packing.YPlane, packing.UvPlane, colorTransform.ValidationTexture, cancellation, timing);
            }
            catch (Exception error) when (error is not GpuOutputSubmittedException)
            {
                throw new GpuOutputSubmittedException(GpuOutputFailureStage.PackedReadback,
                    $"Submitted GPU packed-readback operation failed and was quarantined: {error.Message}", error);
            }
        }

        internal unsafe byte[] PackEncodedForTests(ID3D11Device device, ID3D11DeviceContext context, Half[] values)
        {
            colorTransform.LoadEncodedForTests(device, context, values);
            ResizeEncoded(context, null);
            context.UpdateSubresource(packingConstantsValue, constants);
            return PackAndRead(context, CancellationToken.None, null);
        }

        internal unsafe Half[] ReadEncodedForTests(ID3D11Device device, ID3D11DeviceContext context)
        {
            // 従来の Half 値を使うテストとの互換のため、実際の FP32 ストレージから読み戻した値をここで変換する。
            return Array.ConvertAll(ReadEncodedFloatForTests(device, context), static value => (Half)value);
        }
        internal unsafe float[] ReadEncodedFloatForTests(ID3D11Device device, ID3D11DeviceContext context, bool beforeResize = false)
        {
            using var texture = (!beforeResize ? resize?.EncodedTexture : null)?.QueryInterface<ID3D11Texture2D>() ?? colorTransform.EncodedTexture.QueryInterface<ID3D11Texture2D>();
            var d = texture.Description;
            if (d.Format != Vortice.DXGI.Format.R32G32B32A32_Float)
            {
                throw new InvalidOperationException("FP32 output was narrowed before packing.");
            }

            using var staging = device.CreateTexture2D(d with
            {
                BindFlags = BindFlags.None,
                Usage = ResourceUsage.Staging,
                CPUAccessFlags = CpuAccessFlags.Read
            });
            context.CopyResource(staging, texture);
            var map = context.Map(staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
            try
            {
                var result = new float[checked(d.Width * d.Height * 4)];
                for (int row = 0; row < d.Height; row++)
                {
                    new ReadOnlySpan<float>((byte*)map.DataPointer + checked((nint)((long)row * map.RowPitch)), d.Width * 4).CopyTo(result.AsSpan(row * d.Width * 4, d.Width * 4));
                }

                return result;
            }
            finally { context.Unmap(staging, 0); }
        }

        internal unsafe bool ValidateP010TieRoundingForTests(ID3D11Device device, ID3D11DeviceContext context)
        {
            return packing.ValidateP010TieRoundingForTests(device, context);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
            {
                return;
            }

            if (Volatile.Read(ref quarantined) != 0)
            {
                IsolateNative();
                colorTransform?.Dispose();
                return;
            }
            try
            {
                DisposeAll(readback, packing, resize, colorTransform, constants);
            }
            catch { IsolateNative(); throw; }
            memory?.Dispose();
            memory = null;
        }
        private void IsolateNative()
        {
            memory?.Isolate();
            colorTransform?.IsolateMemory();
            readback?.IsolateNative();
            packing?.IsolateNative();
            resize?.IsolateNative();
            if (constants is { NativePointer: not 0 })
            {
                NativeResourceIsolation.Retain([constants]);
            }
        }
        private Exception PreserveConstructionFailure(Exception primary)
        {
            try
            {
                Dispose();
                return primary;
            }
            catch (Exception cleanup) { return new AggregateException("GPU output construction and rollback both failed.", primary, cleanup); }
        }
        private static void DisposeAll(params IDisposable?[] resources)
        {
            Exception? failure = null;
            foreach (var resource in resources)
            {
                try
                {
                    resource?.Dispose();
                }
                catch (Exception ex) { failure ??= ex; }
            }

            if (failure is not null)
            {
                throw failure;
            }
        }
    }

    internal enum GpuOutputFailureStage
    {
        PipelineState,
        ColorTransform,
        Resize,
        Packing,
        PackedReadback,
    }

    internal sealed class GpuOutputSubmittedException(GpuOutputFailureStage stage, string message, Exception? inner = null) : IOException(message, inner)
    {
        internal GpuOutputFailureStage Stage { get; } = stage;
    }
}
