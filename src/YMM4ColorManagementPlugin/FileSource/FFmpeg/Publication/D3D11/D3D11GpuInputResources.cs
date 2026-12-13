using YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.Memory;
using System.Runtime.InteropServices;
using Vortice.Direct3D11;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Gpu.D3D11.InputFormats;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Planning;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Contracts;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Publication.Gpu.D3D11;
using SharedOutputPreparationStage = YMM4ColorManagementPlugin.FileSource.FFmpeg.Publication.Gpu.D3D11.D3D11CrossDeviceCanonicalBridge.SharedOutputPreparationStage;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.D3D11
{
    internal sealed class D3D11GpuInputResources : IDisposable
    {
        internal readonly ID3D11Device Device;
        internal readonly D3D11CrossDeviceCanonicalBridge Bridge;
        private readonly D3D11InputWorkers workers;
        private readonly int width, height;
        private readonly DecodedPixelStorage storage;
        private int disposed;

        internal D3D11GpuInputResources(ID3D11Device producer, ID3D11Device consumer,
            long generation, SourceRgbReconstructionPlan plan, InputMemoryHost? memoryHost,
            Action<SharedOutputPreparationStage>? beforeSharedOutputPreparationForTests)
        {
            width = plan.Source.Width;
            height = plan.Source.Height;
            storage = plan.Source.Storage;
            Device = producer.QueryInterface<ID3D11Device>();
            try
            {
                workers = new(Device, memoryHost, maximumWorkers: 2);
                try
                {
                    Bridge = new(Device, consumer, width, height, generation, memoryHost: memoryHost,
                        shaderWritable: true, beforeSharedOutputPreparationForTests: beforeSharedOutputPreparationForTests);
                }
                catch
                {
                    workers.Dispose();
                    throw;
                }
            }
            catch
            {
                Device.Dispose();
                throw;
            }
        }

        internal bool Matches(ID3D11Device producer, SourceRgbReconstructionPlan plan)
        {
            if (width != plan.Source.Width || height != plan.Source.Height
                || storage != plan.Source.Storage
                || Bridge.IsStopped)
            {
                return false;
            }

            if (Device.NativePointer == producer.NativePointer)
            {
                return true;
            }

            var iid = new Guid("00000000-0000-0000-C000-000000000046");
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(Device.NativePointer, in iid, out var first));
            try
            {
                Marshal.ThrowExceptionForHR(Marshal.QueryInterface(producer.NativePointer, in iid, out var second));
                try
                {
                    return first == second;
                }
                finally { Marshal.Release(second); }
            }
            finally { Marshal.Release(first); }
        }

        internal bool IsSubmissionStopped => workers.IsSubmissionStopped;

        internal D3D11InputWorkers.WorkerLease? TryRentWorker(out bool reused) => workers.TryRentWorker(out reused);

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0)
            {
                D3D11ColorEncodingDispatch.DisposeAll(Bridge.Dispose, workers.Dispose, Device.Dispose);
            }
        }
    }
}
