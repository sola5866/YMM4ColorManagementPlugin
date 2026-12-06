using YMM4ColorManagementPlugin.FileSource.WIC.Decoding.Wic;
using YMM4ColorManagementPlugin.FileSource.WIC.Decoding.Contracts;
using YMM4ColorManagementPlugin.FileSource.WIC.Execution.Memory;

namespace YMM4ColorManagementPlugin.FileSource.WIC.Decoding
{
    internal sealed class OriginalImageReader(
        Func<DecodedImageColorFacts, string, (string Route, object? Execute, string? Reason)>? plan = null) : IDisposable
    {
        private readonly WicImageReader reader = new();
        private readonly object gate = new();
        private object? endpoint;
        private InputCpuMemoryBudget? budget;
        public object Acquire(string path, CancellationToken cancellation, object? memory)
        {
            // リーダーは一つのホストに属する。取得済みの画像は、リーダーを閉じた後も借用を返すまで有効。
            reader.RequireOpen();
            lock (gate)
            {
                if (budget is null)
                {
                    endpoint = memory;
                    budget = memory is null ? new InputMemoryHost().CpuMemory : new InputCpuMemoryBudget(memory);
                }
                else if (!ReferenceEquals(endpoint, memory))
                {
                    throw new InvalidOperationException("image-reader-memory-owner-differs");
                }
            }
            using var lease = reader.AcquireFile(path, cancellation, budget);
            return lease.AcquireOriginal(plan);
        }
        public void Dispose() => reader.Dispose();
    }
}
