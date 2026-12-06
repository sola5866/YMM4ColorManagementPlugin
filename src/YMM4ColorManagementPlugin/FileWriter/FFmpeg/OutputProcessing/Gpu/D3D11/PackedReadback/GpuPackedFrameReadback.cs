using System.Diagnostics;
using YMM4ColorManagementPlugin.FileWriter.FFmpeg.Execution.Memory;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.OutputProcessing.Gpu.D3D11.PackedReadback
{
    /// <summary>パック済みプレーンの一時領域、完了確認、検証、行ピッチの余白を除いた公開バイトバッファーを管理します。</summary>
    internal sealed class GpuPackedFrameReadback : IDisposable
    {
        private readonly int width, height;
        private readonly int bytes, chromaWidth, chromaHeight;
        private readonly string storage;
        private readonly byte[] packed;
        private readonly ID3D11Texture2D yReadback, uvReadback, validationReadback;
        private readonly ID3D11Query completion;
        private int disposed;

        internal GpuPackedFrameReadback(ID3D11Device device, ResolvedOutputLayout layout, WriterMemoryServices? memoryServices = null)
        {
            width = layout.Width;
            height = layout.Height;
            bytes = layout.SignalBitDepth == 10 ? 2 : 1;
            storage = layout.Storage.PixelFormat;
            chromaWidth = width / (layout.Storage.ChromaSubsampling == "4:4:4" ? 1 : 2);
            chromaHeight = height / (layout.Storage.ChromaSubsampling == "4:2:0" ? 2 : 1);
            packed = memoryServices?.Cpu.AllocateBytes(layout.ByteCount, "writer-packed-output") ?? new byte[layout.ByteCount];
            try
            {
                var yFormat = bytes == 2 ? Format.R16_UInt : Format.R8_UInt;
                var uvFormat = bytes == 2 ? Format.R16G16_UInt : Format.R8G8_UInt;
                yReadback = device.CreateTexture2D(Staging(yFormat, width, height));
                uvReadback = device.CreateTexture2D(Staging(uvFormat, chromaWidth, chromaHeight));
                validationReadback = device.CreateTexture2D(Staging(Format.R32_UInt, 1, 1));
                completion = device.CreateQuery(QueryType.Event);
                GpuOutputConstructionTestHooks.Inject("readback-after-query");
            }
            catch (Exception error)
            {
                throw PreserveConstructionFailure(error);
            }
        }

        internal uint LastValidationValue
        {
            get; private set;
        }

        internal unsafe byte[] SubmitAndRead(ID3D11DeviceContext context, ID3D11Texture2D yPlane, ID3D11Texture2D uvPlane,
            ID3D11Texture2D validation, CancellationToken cancellation, IWriterPipelineStageObserver? timing)
        {
            context.CopyResource(yReadback, yPlane);
            context.CopyResource(uvReadback, uvPlane);
            context.CopyResource(validationReadback, validation);
            context.End(completion);
            timing?.MarkGpuOutputSubmitEnd();
            var wait = Stopwatch.StartNew();
            while (!context.IsDataAvailable(completion))
            {
                cancellation.ThrowIfCancellationRequested();
                if (wait.Elapsed > TimeSpan.FromSeconds(10))
                {
                    throw new TimeoutException("GPU output completion timed out.");
                }

                Thread.Yield();
            }
            timing?.MarkGpuOutputComplete();
            timing?.MarkPackEnd();
            timing?.MarkMapStart();
            var validationMap = context.Map(validationReadback, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
            try
            {
                LastValidationValue = validationMap.DataPointer == 0 ? uint.MaxValue : *(uint*)validationMap.DataPointer;
                if (validationMap.DataPointer == 0)
                {
                    throw new InvalidDataException("GPU validation staging layout is invalid.");
                }
                // 数値のフラグは診断用とし、最終的な整数コードはパッキング処理で確定する。

            }
            finally { context.Unmap(validationReadback, 0); }
            var yMap = context.Map(yReadback, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
            try
            {
                var uvMap = context.Map(uvReadback, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
                timing?.MarkMapEnd();
                try
                {
                    var rowBytes = checked(width * bytes);
                    var uvRowBytes = checked(chromaWidth * 2 * bytes);
                    if (yMap.DataPointer == 0 || uvMap.DataPointer == 0 || yMap.RowPitch < rowBytes || uvMap.RowPitch < uvRowBytes)
                    {
                        throw new InvalidDataException("GPU packed staging layout is invalid.");
                    }

                    timing?.MarkCpuCopyStart();
                    if (storage == "rgb24")
                    {
                        for (int row = 0; row < height; row++)
                        {
                            var y = new ReadOnlySpan<byte>((byte*)yMap.DataPointer + checked((nint)((long)row * yMap.RowPitch)), rowBytes);
                            var uv = new ReadOnlySpan<byte>((byte*)uvMap.DataPointer + checked((nint)((long)row * uvMap.RowPitch)), uvRowBytes);
                            for (int x = 0; x < width; x++)
                            {
                                var offset = (row * width + x) * 3;
                                packed[offset] = uv[x * 2 + 1];
                                packed[offset + 1] = y[x];
                                packed[offset + 2] = uv[x * 2];
                            }
                        }
                    }
                    else
                    {
                        for (int row = 0; row < height; row++)
                        {
                            new ReadOnlySpan<byte>((byte*)yMap.DataPointer + checked((nint)((long)row * yMap.RowPitch)), rowBytes).CopyTo(packed.AsSpan(row * rowBytes, rowBytes));
                        }

                        var offset = checked(rowBytes * height);
                        for (int row = 0; row < chromaHeight; row++)
                        {
                            var uv = new ReadOnlySpan<byte>((byte*)uvMap.DataPointer + checked((nint)((long)row * uvMap.RowPitch)), uvRowBytes);
                            if (storage is "nv12" or "p010le")
                            {
                                uv.CopyTo(packed.AsSpan(offset + row * uvRowBytes, uvRowBytes));
                            }
                            else
                            {
                                for (int x = 0; x < chromaWidth; x++)
                                {
                                    var sample = row * chromaWidth + x;
                                    uv.Slice(x * 2 * bytes, bytes).CopyTo(packed.AsSpan(offset + sample * bytes, bytes));
                                    uv.Slice((x * 2 + 1) * bytes, bytes).CopyTo(packed.AsSpan(offset + chromaWidth * chromaHeight * bytes + sample * bytes, bytes));
                                }
                            }
                        }
                    }
                    timing?.MarkCpuCopyEnd();
                }
                finally { context.Unmap(uvReadback, 0); }
            }
            finally { context.Unmap(yReadback, 0); }
            return packed;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
            {
                return;
            }

            try
            {
                DisposeAll(completion, validationReadback, uvReadback, yReadback);
            }
            catch { IsolateNative(); throw; }
            GpuOutputConstructionTestHooks.ObserveDisposed("packed-readback");
        }
        internal void IsolateNative() => NativeResourceIsolation.Retain(new SharpGen.Runtime.ComObject?[] { completion, validationReadback, uvReadback, yReadback }.OfType<SharpGen.Runtime.ComObject>().Where(r => r.NativePointer != 0));

        private Exception PreserveConstructionFailure(Exception primary)
        {
            try
            {
                Dispose();
                return primary;
            }
            catch (Exception cleanup) { return new GpuOutputResourceCleanupException("GPU packed readback construction and rollback both failed.", primary, cleanup); }
        }

        private static Texture2DDescription Staging(Format format, int width, int height) => new(format, width, height, mipLevels: 1, bindFlags: BindFlags.None, usage: ResourceUsage.Staging, cpuAccessFlags: CpuAccessFlags.Read);
        private static void DisposeAll(params IDisposable?[] resources)
        {
            Exception? failure = null;
            foreach (var resource in resources)
            {
                try
                {
                    GpuOutputConstructionTestHooks.DisposeNative(resource, "packed-readback");
                }
                catch (Exception ex) { failure ??= ex; }
            }

            if (failure is not null)
            {
                throw new GpuOutputResourceCleanupException("packed-readback native cleanup failed.", failure);
            }
        }
    }
}
