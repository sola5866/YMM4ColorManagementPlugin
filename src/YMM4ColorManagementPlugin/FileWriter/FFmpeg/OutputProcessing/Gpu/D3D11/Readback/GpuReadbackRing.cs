using Vortice.Direct3D11;
using YMM4ColorManagementPlugin.FileWriter.FFmpeg.OutputProcessing.Gpu.D3D11.Completion;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.OutputProcessing.Gpu.D3D11.Readback
{
    /// <summary>GPU ワーカーが投入と回収を直列に行い、回収を終えたスロットだけを次の投入に使います。</summary>
    internal sealed class GpuReadbackRing : IDisposable
    {
        private readonly GpuReadbackSlot[] slots;
        private int head, count;
        private bool disposed;

        internal GpuReadbackRing(ID3D11Device device, PackedBufferLayout layout,
            GpuCompletionQueue completions, WriterMemoryServices memoryServices, int depth)
        {
            if (depth is < 1 or > 3)
            {
                throw new ArgumentOutOfRangeException(nameof(depth));
            }

            slots = new GpuReadbackSlot[depth];
            try
            {
                for (var index = 0; index < depth; index++)
                {
                    try
                    {
                        slots[index] = new GpuReadbackSlot(device, layout, completions, memoryServices);
                    }
                    catch (Exception error) when (FrameSlotCapacityException.IsGpuCapacity(error, device))
                    {
                        throw new FrameSlotCapacityException("GPU readback", index, error);
                    }
                }
            }
            catch (Exception error)
            {
                try
                {
                    Dispose();
                }
                catch (Exception cleanup)
                {
                    throw new GpuOutputResourceCleanupException("GPU readback ring construction and rollback failed.", error, cleanup);
                }

                throw;
            }
        }

        internal bool HasPending => count != 0;
        internal int QuarantinedCount => slots.Count(slot => slot.State == GpuReadbackState.Quarantined);

        internal GpuReadbackSlot Reserve(long sequence, ID3D11Device device, ID3D11DeviceContext context, bool measureGpuTime)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (count == slots.Length)
            {
                throw new InvalidOperationException("The GPU readback ring is full.");
            }

            var slot = slots[(head + count) % slots.Length];
            slot.Reserve(sequence, device, context, measureGpuTime);
            count++;
            return slot;
        }

        internal void CancelReservation()
        {
            slots[(head + count - 1) % slots.Length].CancelReservation();
            count--;
        }

        internal void Read(long sequence, byte[]? destination, CancellationToken cancellation, IWriterPipelineStageObserver? timing)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!HasPending)
            {
                throw new InvalidOperationException("The GPU readback ring is empty.");
            }

            slots[head].Read(sequence, destination, cancellation, timing);
            head = (head + 1) % slots.Length;
            count--;
        }

        internal void Quarantine()
        {
            List<Exception>? failures = null;
            foreach (var slot in slots)
            {
                if (slot.State == GpuReadbackState.Free)
                {
                    continue;
                }

                try
                {
                    slot.Quarantine();
                }
                catch (Exception error)
                {
                    (failures ??= []).Add(error);
                }
            }

            if (failures is not null)
            {
                throw new GpuOutputResourceCleanupException("GPU readback ring isolation failed.", [.. failures]);
            }
        }

        public void Dispose()
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            List<Exception>? failures = null;
            for (var index = slots.Length - 1; index >= 0; index--)
            {
                try
                {
                    slots[index]?.Dispose();
                }
                catch (Exception error)
                {
                    (failures ??= []).Add(error);
                }
            }

            if (failures is not null)
            {
                throw new GpuOutputResourceCleanupException("GPU readback ring cleanup failed.", [.. failures]);
            }
        }
    }
}
