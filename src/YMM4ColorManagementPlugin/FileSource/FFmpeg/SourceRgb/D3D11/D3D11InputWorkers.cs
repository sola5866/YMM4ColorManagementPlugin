using Vortice.Direct3D11;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.Memory;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Gpu.D3D11.InputFormats;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Gpu.D3D11.Submission;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.D3D11
{
    // 一つの D3D11 デバイス世代のワーカーに、同じ不変シェーダーを貸し出す。
    // ワーカーは記録コンテキストと可変資源を持ち、変換ごとに排他的に借りる。
    internal sealed class D3D11InputWorkers : IDisposable
    {
        private readonly ID3D11Device device;
        private readonly object workerGate = new();
        private readonly InputMemoryHost? memoryHost;
        private readonly int maximumWorkers;
        private readonly List<WorkerResources> workers;
        private readonly D3D11ColorEncodingDispatch.SharedShaders shaders;
        private bool retired;
        private int leaseCount;

        internal D3D11InputWorkers(ID3D11Device device, InputMemoryHost? memoryHost, int maximumWorkers)
        {
            this.memoryHost = memoryHost;
            this.maximumWorkers = maximumWorkers;
#pragma warning disable IDE0028 // ワーカーを登録する前に既存の上限分の容量を確保する。
            workers = new(maximumWorkers);
#pragma warning restore IDE0028
            this.device = device.QueryInterface<ID3D11Device>();
            shaders = new(this.device);
        }

        internal int ShaderCount => shaders.Count;

        internal bool IsSubmissionStopped
        {
            get
            {
                lock (workerGate)
                {
                    return workers.Exists(static worker => worker.Submission.IsSubmissionStopped);
                }
            }
        }

        internal WorkerLease? TryRentWorker(out bool reused)
        {
            lock (workerGate)
            {
                reused = false;
                if (retired || workers.Exists(static worker => worker.Submission.IsSubmissionStopped))
                {
                    return null;
                }

                var worker = workers.Find(static entry => !entry.Leased);
                reused = worker is not null;
                if (worker is null)
                {
                    if (workers.Count == maximumWorkers)
                    {
                        return null;
                    }

                    worker = new WorkerResources(device, memoryHost, shaders);
                    workers.Add(worker);
                }

                var lease = new WorkerLease(this, worker);
                worker.Submission.BeginExclusiveUse();
                worker.Leased = true;
                leaseCount++;
                return lease;
            }
        }

        private void ReturnWorker(WorkerResources worker)
        {
            bool release;
            lock (workerGate)
            {
                worker.Submission.EndExclusiveUse();
                worker.Leased = false;

                release = --leaseCount == 0 && retired;
            }

            if (release)
            {
                ReleaseWorkerResources();
            }
        }

        private void ReleaseWorkerResources()
        {
            var errors = new List<Exception>();
            for (var index = workers.Count - 1; index >= 0; index--)
            {
                InputResourceCleanup.TryDispose(workers[index].Dispose, errors);
            }

            InputResourceCleanup.TryDispose(shaders.Dispose, errors);
            InputResourceCleanup.TryDispose(device.Dispose, errors);
            if (errors.Count != 0)
            {
                throw new AggregateException("GPU input workers cleanup failed.", errors);
            }
        }

        public void Dispose()
        {
            bool release;
            lock (workerGate)
            {
                if (retired)
                {
                    return;
                }

                retired = true;
                release = leaseCount == 0;
            }

            // 借用中の場合は、最後の返却時に共有シェーダーとデバイスも破棄する。
            if (release)
            {
                ReleaseWorkerResources();
            }
        }

        internal sealed class WorkerLease(D3D11InputWorkers pool, WorkerResources worker) : IDisposable
        {
            private D3D11InputWorkers? owner = pool;

            internal D3D11DecodedInputToSourceRgbConverter Converter
            {
                get
                {
                    ObjectDisposedException.ThrowIf(Volatile.Read(ref owner) is null, this);
                    return worker.Converter;
                }
            }

            internal D3D11CpuInputToSourceRgbConverter CpuConverter
            {
                get
                {
                    ObjectDisposedException.ThrowIf(Volatile.Read(ref owner) is null, this);
                    return worker.CpuConverter;
                }
            }

            internal D3D11DeviceSubmissionOwner Submission
            {
                get
                {
                    ObjectDisposedException.ThrowIf(Volatile.Read(ref owner) is null, this);
                    return worker.Submission;
                }
            }

            public void Dispose() => Interlocked.Exchange(ref owner, null)?.ReturnWorker(worker);
        }

        internal sealed class WorkerResources : IDisposable
        {
            internal bool Leased;
            internal readonly D3D11DeviceSubmissionOwner Submission;
            private readonly D3D11ColorEncodingDispatch.SharedShaders shaders;
            private D3D11DecodedInputToSourceRgbConverter? converter;
            private D3D11CpuInputToSourceRgbConverter? cpuConverter;

            internal WorkerResources(ID3D11Device device, InputMemoryHost? memoryHost,
                D3D11ColorEncodingDispatch.SharedShaders shaders)
            {
                this.shaders = shaders;
                Submission = new(device, memoryHost, reuseDeferredContext: true, useExclusiveLease: true);
            }

            internal D3D11DecodedInputToSourceRgbConverter Converter =>
                converter ??= new(Submission, reuseResources: true, sharedShaders: shaders);

            internal D3D11CpuInputToSourceRgbConverter CpuConverter => cpuConverter ??= new(Submission, shaders);

            public void Dispose() => D3D11ColorEncodingDispatch.DisposeAll(
                () => cpuConverter?.Dispose(), () => converter?.Dispose(), Submission.Dispose);
        }
    }
}
