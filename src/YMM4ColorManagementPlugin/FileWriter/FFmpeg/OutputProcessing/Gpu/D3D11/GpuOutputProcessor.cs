using YMM4ColorManagementPlugin.Rendering.DirectX;
using SharpGen.Runtime;
using Vortice.Direct3D11;
using YMM4ColorManagementPlugin.FileWriter.FFmpeg.OutputProcessing.Gpu.D3D11.Completion;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.OutputProcessing.Gpu.D3D11
{
    /// <summary>確定した SDR・PQ・HLG の GPU 出力を処理します。必要に応じて符号化済み RGB をリサイズし、パック済みの画素だけを読み戻します。</summary>
    internal sealed class GpuOutputProcessor : IDisposable
    {
        internal const string EquivalenceContract = "gpu-output-equivalence-v1";
        internal const string HdrEquivalenceContract = "gpu-hdr-output-equivalence-v1";
        internal ID3D11Buffer PackedBufferForTests => packing.Output;
        private readonly GpuEncodedRgbResizeStage? resize;
        private readonly GpuColorTransformStage colorTransform;
        private readonly GpuPackingStage packing;
        private readonly GpuReadbackRing readback;
        private readonly int byteCount;
        private int disposed, terminal, quarantined;
        private IResourceMemoryAllocation? memory;
        private long publishedBytes;
        // デバイスは入力プールから借りる。計測器が所有するのはクエリだけ。
        private readonly ID3D11Device device;
        internal int QuarantinedSlotCountForTests => readback.QuarantinedCount;
        internal long ColorTransformDispatchCountForTests
        {
            get; private set;
        }
        internal bool TerminalForTests => Volatile.Read(ref terminal) != 0;
        internal bool IsQuarantined => Volatile.Read(ref quarantined) != 0;
        internal long PublishedBytesForTests => Volatile.Read(ref publishedBytes);

        internal GpuOutputProcessor(ID3D11Device device, ResolvedOutputImagePlan plan, GpuOutputSupportDecision support,
            Func<ID3D11Device, int, int, IColorTextureTransform> colorFactory, WriterMemoryServices memoryServices,
            GpuCompletionQueue completions, int readbackDepth)
        {
            ArgumentNullException.ThrowIfNull(plan);
            ArgumentNullException.ThrowIfNull(support);
            if (!support.IsSupported)
            {
                throw new NotSupportedException("The GPU output processor supports resolved RGB/YUV output with encoded RGB resize.");
            }

            this.device = device;
            var width = plan.SourceWidth;
            var height = plan.SourceHeight;
            string? allocating = null;
            try
            {
                GpuOutputRuntimeCapabilities.Require(device);
                var layout = plan.Layout;
                var buffer = PackedBufferLayout.Create(layout);
                byteCount = buffer.ValidBytes;
                memory = memoryServices.Reserve(FramePipelinePlan.PackingAndResizeBytes(plan, buffer), 0, "writer-packing-resize");
                allocating = "GPU color transform";
                colorTransform = new GpuColorTransformStage(device, width, height, colorFactory);
                GpuOutputConstructionTestHooks.Inject("after-color-stage");
                if (plan.RequiresResize)
                {
                    allocating = "GPU resize";
                    resize = new GpuEncodedRgbResizeStage(device, width, height, plan.Layout.Width, plan.Layout.Height, float32: true, memoryServices: memoryServices);
                    GpuOutputConstructionTestHooks.Inject("after-resize-stage");
                }
                allocating = "GPU packing";
                packing = new GpuPackingStage(device, layout, buffer);
                GpuOutputConstructionTestHooks.Inject("after-packing-stage");
                allocating = null;
                readback = new GpuReadbackRing(device, buffer, completions, memoryServices, readbackDepth);
                memory?.Commit();
            }
            catch (SharpGenException error) when (allocating is not null && FrameSlotCapacityException.IsGpuCapacity(error, device))
            {
                // 固定面の確保失敗では多重度を変えず、対象資源と入出力寸法を伝える。
                throw PreserveConstructionFailure(new InsufficientMemoryException(
                    $"Insufficient memory for {allocating} at {width}x{height} → {plan.Layout.Width}x{plan.Layout.Height}.", error));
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

        /// <summary>呼び出し側が即時コンテキストを保護している間に、コピーと完了点の発行までを済ませます。</summary>
        internal void Submit(ID3D11DeviceContext context, ID3D11ShaderResourceView source, long sequence,
            IWriterPipelineStageObserver? timing)
        {
            EnsureActive();
            var slot = readback.Reserve(sequence, device, context, timing?.MeasureGpuTime == true);
            var submitted = false;
            try
            {
                using (timing?.Measure(WriterStage.Color))
                {
                    colorTransform.Dispatch(context, source, ref submitted);
                }

                ColorTransformDispatchCountForTests++;
                submitted = true;
                SubmitEncoded(context, slot, timing);
            }
            catch (Exception error)
            {
                slot.EndTiming(context);
                if (!submitted)
                {
                    readback.CancelReservation();
                    throw;
                }

                Quarantine();
                if (error is GpuOutputSubmittedException)
                {
                    throw;
                }

                throw new GpuOutputSubmittedException(GpuOutputFailureStage.ColorTransform,
                    "Submitted GPU color-transform operation failed and was quarantined.", error);
            }
        }

        private void SubmitEncoded(ID3D11DeviceContext context, GpuReadbackSlot slot, IWriterPipelineStageObserver? timing)
        {
            var encoded = colorTransform.EncodedView;
            var stage = GpuOutputFailureStage.Resize;
            try
            {
                if (resize is not null)
                {
                    using var resizeStage = timing?.Measure(WriterStage.Resize);
                    resize.Dispatch(context, encoded);
                }

                // 同じ命令列で前のコピーより後に上書きするため、中間面は全スロットで共有できる。
                stage = GpuOutputFailureStage.Packing;
                using var packStage = timing?.Measure(WriterStage.PackSubmit);
                packing.Dispatch(context, resize?.EncodedView ?? encoded);
                stage = GpuOutputFailureStage.PackedReadback;
                slot.Submit(context, packing.Output);
            }
            catch (Exception error) when (error is not GpuOutputSubmittedException)
            {
                throw new GpuOutputSubmittedException(stage, $"Submitted GPU {stage} operation failed.", error);
            }
        }

        /// <summary>投入順に完了を待ち、呼び出し側が所有する配列へ画素を読み戻します。</summary>
        internal void Read(long sequence, byte[] destination, CancellationToken cancellation, IWriterPipelineStageObserver? timing)
        {
            EnsureActive();
            try
            {
                readback.Read(sequence, destination, cancellation, timing);
                Interlocked.Add(ref publishedBytes, byteCount);
            }
            catch (Exception error)
            {
                Quarantine();
                throw new GpuOutputSubmittedException(GpuOutputFailureStage.PackedReadback,
                    "Submitted GPU packed-readback operation failed and was quarantined.", error);
            }
        }

        /// <summary>送信停止後は画素を読み出さず、完了を確認したスロットだけを解放します。</summary>
        internal void Discard(long sequence, CancellationToken cancellation)
        {
            EnsureActive();
            readback.Read(sequence, null, cancellation, null);
        }

        private void EnsureActive()
        {
            ObjectDisposedException.ThrowIf(disposed != 0, this);
            if (Volatile.Read(ref terminal) != 0)
            {
                throw new GpuOutputSubmittedException(GpuOutputFailureStage.PipelineState,
                    "GPU output processor is terminal and cannot be reused.");
            }
        }

        /// <summary>GPU ワーカーが停止するとき、未回収のスロットとその命令で使う共有資源を隔離します。</summary>
        internal void Quarantine()
        {
            Volatile.Write(ref terminal, 1);
            if (readback.HasPending && Interlocked.Exchange(ref quarantined, 1) == 0)
            {
                try
                {
                    readback.Quarantine();
                }
                finally
                {
                    IsolateNative();
                }
            }
        }

        internal void SubmitEncodedForTests(ID3D11Device device, ID3D11DeviceContext context, Half[] values,
            long sequence, IWriterPipelineStageObserver? timing = null)
        {
            EnsureActive();
            var slot = readback.Reserve(sequence, device, context, timing?.MeasureGpuTime == true);
            try
            {
                colorTransform.LoadEncodedForTests(device, context, values);
                SubmitEncoded(context, slot, timing);
            }
            catch
            {
                slot.EndTiming(context);
                Quarantine();
                throw;
            }
        }

        internal byte[] PackEncodedForTests(ID3D11Device device, ID3D11DeviceContext context, Half[] values,
            IWriterPipelineStageObserver? timing = null)
        {
            var result = new byte[byteCount];
            SubmitEncodedForTests(device, context, values, 0, timing);
            Read(0, result, CancellationToken.None, timing);
            return result;
        }

        internal Half[] ReadEncodedForTests(ID3D11Device device, ID3D11DeviceContext context)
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
            finally
            {
                context.Unmap(staging, 0);
            }
        }

        internal bool ValidateP010TieRoundingForTests(ID3D11Device device, ID3D11DeviceContext context)
        {
            return GpuPackingStage.ValidateP010TieRoundingForTests(device, context);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
            {
                return;
            }

            if (readback?.HasPending == true)
            {
                try
                {
                    Quarantine();
                }
                finally
                {
                    // 空きスロットだけを解放し、色変換側にも隔離済みの寿命を引き渡す。
                    DisposeAll(readback, colorTransform);
                }

                return;
            }

            try
            {
                DisposeAll(readback, packing, resize, colorTransform);
            }
            catch
            {
                memory?.Isolate();
                throw;
            }

            memory?.Dispose();
            memory = null;
        }

        private void IsolateNative()
        {
            packing.IsolateNative();
            resize?.IsolateNative();
            try
            {
                colorTransform.IsolateMemory();
            }
            finally
            {
                memory?.Isolate();
            }
        }

        private Exception PreserveConstructionFailure(Exception primary)
        {
            try
            {
                Dispose();
                return primary;
            }
            catch (Exception cleanup)
            {
                return new AggregateException("GPU output construction and rollback both failed.", primary, cleanup);
            }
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
                catch (Exception ex)
                {
                    failure ??= ex;
                }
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
