using Vortice.Direct3D11;
using YMM4ColorManagementPlugin.FileWriter.FFmpeg.OutputProcessing.Gpu.D3D11.Completion;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.OutputProcessing.Gpu.D3D11.Readback
{
    internal enum GpuReadbackState
    {
        Free,
        Reserved,
        Submitted,
        Ready,
        Mapped,
        Quarantined,
    }

    /// <summary>一つのフレームが読み戻しを終えるまで、ステージングバッファーと完了点を占有します。</summary>
    internal sealed class GpuReadbackSlot : IDisposable
    {
        private readonly PackedBufferLayout layout;
        private readonly ID3D11Buffer staging;
        private readonly GpuCompletionQueue completions;
        private readonly GpuCompletionPoint completion;
        private readonly IResourceMemoryAllocation memory;
        private GpuOutputTimer? timer;
        private long generation, sequence;
        private bool disposed;

        internal GpuReadbackSlot(ID3D11Device device, PackedBufferLayout layout,
            GpuCompletionQueue completions, WriterMemoryServices memoryServices)
        {
            this.completions = completions;
            this.layout = layout;
            memory = memoryServices.Reserve(0, layout.AllocatedBytes, "writer-readback-slot");
            try
            {
                staging = device.CreateBuffer(new BufferDescription(layout.AllocatedBytes, BindFlags.None,
                    ResourceUsage.Staging, CpuAccessFlags.Read));
                completion = completions.CreatePoint();
                GpuOutputConstructionTestHooks.Inject("readback-after-query");
                memory.Commit();
            }
            catch (Exception error)
            {
                try
                {
                    Dispose();
                }
                catch (Exception cleanup)
                {
                    throw new GpuOutputResourceCleanupException("GPU readback slot construction and rollback failed.", error, cleanup);
                }

                throw;
            }
        }

        internal GpuReadbackState State { get; private set; }

        internal void Reserve(long frameSequence, ID3D11Device device, ID3D11DeviceContext context, bool measureGpuTime)
        {
            Require(GpuReadbackState.Free);
            generation = checked(generation + 1);
            sequence = frameSequence;
            State = GpuReadbackState.Reserved;
            if (measureGpuTime)
            {
                timer ??= new GpuOutputTimer();
                timer.Begin(device, context);
            }
        }

        internal void CancelReservation()
        {
            Require(GpuReadbackState.Reserved);
            // 計測開始後に色変換が投入前に失敗した場合、クエリの完了だけは証明できない。
            timer?.IsolateNative();
            timer = null;
            State = GpuReadbackState.Free;
        }

        internal void EndTiming(ID3D11DeviceContext context) => timer?.End(context);

        internal void Submit(ID3D11DeviceContext context, ID3D11Buffer output)
        {
            Require(GpuReadbackState.Reserved);
            context.CopyResource(staging, output);
            EndTiming(context);
            completion.Signal(generation, sequence);
            State = GpuReadbackState.Submitted;
        }

        internal void Read(long frameSequence, byte[]? destination, CancellationToken cancellation,
            IWriterPipelineStageObserver? timing)
        {
            Require(GpuReadbackState.Submitted);
            if (sequence != frameSequence)
            {
                throw new InvalidOperationException("GPU readback sequence differs from the oldest submission.");
            }

            using (timing?.Measure(WriterStage.GpuWait))
            {
                cancellation.ThrowIfCancellationRequested();
                completion.Wait(cancellation);
            }

            State = GpuReadbackState.Ready;
            if (destination is not null)
            {
                MapAndCopy(destination, cancellation, timing);
            }

            State = GpuReadbackState.Free;
        }

        private unsafe void MapAndCopy(byte[] destination, CancellationToken cancellation, IWriterPipelineStageObserver? timing)
        {
            if (destination.Length < layout.ValidBytes)
            {
                throw new ArgumentException("Packed frame buffer is too small.", nameof(destination));
            }

            var map = timing?.Measure(WriterStage.Map,
                gpuMilliseconds: timer is null ? null : completions.ReadMilliseconds(timer));
            var mapped = completions.Map(staging);
            try
            {
                State = GpuReadbackState.Mapped;
                map?.Dispose();
                cancellation.ThrowIfCancellationRequested();
                if (mapped.DataPointer == 0)
                {
                    throw new InvalidDataException("GPU packed staging buffer is invalid.");
                }

                // スロットの占有中は描画ロック外でも読み取れる。各プレーン末尾の余白だけを飛ばす。
                using var cpuCopy = timing?.Measure(WriterStage.CpuCopy, layout.ValidBytes);
                fixed (byte* target = destination)
                {
                    for (int i = 0; i < layout.Planes.Count; i++)
                    {
                        var plane = layout.Planes[i];
                        Buffer.MemoryCopy((byte*)mapped.DataPointer + plane.GpuOffset, target + plane.PackedOffset,
                            destination.Length - plane.PackedOffset, plane.ValidBytes);
                    }
                }
            }
            finally
            {
                completions.Unmap(staging);
            }
        }

        private void Require(GpuReadbackState expected)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (State != expected)
            {
                throw new InvalidOperationException($"GPU readback slot is {State}, expected {expected}.");
            }
        }

        internal void Quarantine()
        {
            if (State == GpuReadbackState.Quarantined)
            {
                return;
            }

            State = GpuReadbackState.Quarantined;
            if (staging is { NativePointer: not 0 })
            {
                NativeResourceIsolation.Retain([staging]);
            }

            timer?.IsolateNative();
            completion?.Quarantine();
            memory.Isolate();
        }

        public void Dispose()
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            if (State != GpuReadbackState.Free)
            {
                Quarantine();
                return;
            }

            try
            {
                timer?.Dispose();
                DisposeAll(completion, staging);
            }
            catch
            {
                Quarantine();
                throw;
            }

            memory.Dispose();
            GpuOutputConstructionTestHooks.ObserveDisposed("packed-readback");
        }

        private static void DisposeAll(params IDisposable?[] resources)
        {
            Exception? failure = null;
            foreach (var resource in resources)
            {
                try
                {
                    GpuOutputConstructionTestHooks.DisposeNative(resource, "packed-readback");
                }
                catch (Exception ex)
                {
                    failure ??= ex;
                }
            }

            if (failure is not null)
            {
                throw new GpuOutputResourceCleanupException("packed-readback native cleanup failed.", failure);
            }
        }
    }
}
