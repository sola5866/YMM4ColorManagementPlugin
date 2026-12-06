namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Gpu.D3D11.InputFormats
{
    /// <summary>各変換器の既存の固定長 Lazy 配列を参照します。
    /// 先読み時の準備に失敗しても、後続の要求時に改めて準備できます。</summary>
    internal static class CanonicalShaderBytecodePreparation
    {
        internal static byte[] Get(Lazy<byte[]>[] slots, int index, Func<int, byte[]> compile,
            bool preparation = false, CancellationToken cancellation = default)
        {
            while (true)
            {
                cancellation.ThrowIfCancellationRequested();
                var slot = Volatile.Read(ref slots[index]);
                lock (slot)
                {
                    if (!ReferenceEquals(slot, Volatile.Read(ref slots[index])))
                    {
                        continue;
                    }

                    cancellation.ThrowIfCancellationRequested();
                    byte[] result;
                    try
                    {
                        result = slot.Value;
                    }
                    catch when (preparation)
                    {
                        Interlocked.CompareExchange(ref slots[index], new Lazy<byte[]>(() => compile(index)), slot);
                        throw;
                    }
                    cancellation.ThrowIfCancellationRequested();
                    return result;
                }
            }
        }
    }
}
