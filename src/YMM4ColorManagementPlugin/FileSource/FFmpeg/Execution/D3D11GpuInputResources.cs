using YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.Memory;
using System.Runtime.InteropServices;
using Vortice.Direct3D11;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Gpu.D3D11.InputFormats;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Gpu.D3D11.Submission;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Planning;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Contracts;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Publication.Gpu.D3D11;
using SharedOutputPreparationStage = YMM4ColorManagementPlugin.FileSource.FFmpeg.Publication.Gpu.D3D11.D3D11CrossDeviceCanonicalBridge.SharedOutputPreparationStage;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution
{
    // この資源一式は経路側で順番に使う。公開用ブリッジがワーカーの交代をまたいで
    // FP32 サーフェスを保持する。変換器とコマンド発行の所有者は
    // 現在のワーカーに属し、一緒に切り替える。
    internal sealed class D3D11GpuInputResources : IDisposable
    {
        internal readonly ID3D11Device Device;
        internal readonly D3D11CrossDeviceCanonicalBridge Bridge;
        private readonly InputMemoryHost? memoryHost;
        private WorkerResources? worker;

        internal D3D11DeviceSubmissionOwner Submission => worker!.Submission;
        internal D3D11DecodedInputToSourceRgbConverter Converter => worker!.Converter;
        private readonly int width, height, program;
        private readonly bool preferDirectSharedOutput;
        private readonly DecodedPixelStorage storage;
        internal SharedOutputPreparationStage? UnsupportedSharedOutputStage
        {
            get;
        }
        internal int? UnsupportedSharedOutputHResult
        {
            get;
        }

        internal D3D11GpuInputResources(ID3D11Device producer, ID3D11Device consumer,
            long generation, SourceRgbReconstructionPlan plan, InputMemoryHost? memoryHost, bool preferDirectSharedOutput,
            Action<SharedOutputPreparationStage>? beforeSharedOutputPreparationForTests)
        {
            Device = producer.QueryInterface<ID3D11Device>();
            this.memoryHost = memoryHost;
            width = plan.Source.Width;
            height = plan.Source.Height;
            this.preferDirectSharedOutput = preferDirectSharedOutput;
            storage = plan.Source.Storage;
            program = D3D11CpuPackedRgbToSourceRgbConverter.GetProgramIndex(plan);
            try
            {
                worker = new WorkerResources(Device, memoryHost);
                try
                {
                    Bridge = new(Device, consumer, width, height, generation, memoryHost: memoryHost,
                        shaderWritable: preferDirectSharedOutput,
                        beforeSharedOutputPreparationForTests: beforeSharedOutputPreparationForTests);
                }
                catch (D3D11CrossDeviceCanonicalBridge.SharedOutputUnsupportedException error)
                {
                    UnsupportedSharedOutputStage = error.Stage;
                    UnsupportedSharedOutputHResult = error.InnerException!.HResult;
                    Bridge = new(Device, consumer, width, height, generation, memoryHost: memoryHost);
                }
            }
            catch
            {
                try
                {
                    ReleaseWorker();
                }
                finally { Device.Dispose(); }
                throw;
            }
        }
        internal bool Matches(ID3D11Device producer, SourceRgbReconstructionPlan plan, bool preferDirectSharedOutput)
        {
            if (this.preferDirectSharedOutput != preferDirectSharedOutput || width != plan.Source.Width || height != plan.Source.Height
                || storage != plan.Source.Storage || program != D3D11CpuPackedRgbToSourceRgbConverter.GetProgramIndex(plan)
                || worker is not { } active || active.Submission.IsSubmissionStopped || Bridge.IsStopped)
            {
                return false;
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
        // 経路のライフサイクル用ロックを保持した状態で呼ぶ。
        // 次のワーカーがブリッジを使う前に、直前の成功した実行で両方のキューの完了を確認済み。
        internal bool ReuseOrReplaceWorker()
        {
            if (worker?.Thread == Environment.CurrentManagedThreadId)
            {
                return true;
            }

            ReleaseWorker();
            worker = new WorkerResources(Device, memoryHost);
            return false;
        }

        private void ReleaseWorker()
        {
            var retired = worker;
            worker = null;
            retired?.Dispose();
        }

        public void Dispose()
        {
            var errors = new List<Exception>();
            TryDispose(Bridge.Dispose, errors);
            TryDispose(ReleaseWorker, errors);
            TryDispose(Device.Dispose, errors);
            if (errors.Count != 0)
            {
                throw new AggregateException("GPU input cache cleanup failed.", errors);
            }
        }

        private sealed class WorkerResources : IDisposable
        {
            internal readonly int Thread = Environment.CurrentManagedThreadId;
            internal readonly D3D11DeviceSubmissionOwner Submission;
            internal readonly D3D11DecodedInputToSourceRgbConverter Converter;

            internal WorkerResources(ID3D11Device device, InputMemoryHost? memoryHost)
            {
                Submission = new(device, memoryHost);
                try
                {
                    Converter = new(Submission, reuseResources: true);
                }
                catch { Submission.Dispose(); throw; }
            }

            public void Dispose()
            {
                var errors = new List<Exception>();
                TryDispose(Converter.Dispose, errors);
                TryDispose(Submission.Dispose, errors);
                if (errors.Count != 0)
                {
                    throw new AggregateException("GPU input worker cleanup failed.", errors);
                }
            }
        }
        private static void TryDispose(Action action, List<Exception> errors)
        {
            try
            {
                action();
            }
            catch (Exception error) { errors.Add(error); }
        }

    }
}
