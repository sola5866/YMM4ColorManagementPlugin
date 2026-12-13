using System.Numerics;
using System.Runtime.InteropServices;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Encoding.Audio
{
    /// <summary>受け取った左右一組を 1 サンプルとして数えます。一時ファイルの削除は出力トランザクションが担当します。</summary>
    internal sealed class AudioSampleSpool(string path) : IDisposable
    {
        private readonly FileStream stream = new(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 256 * 1024, FileOptions.SequentialScan);

        internal long Samples { get; private set; }

        internal void Write(ReadOnlySpan<float> samples)
        {
            if (samples.Length % 2 != 0 || !AllFinite(samples))
            {
                throw new InvalidDataException("Audio must be finite interleaved stereo floats.");
            }

            long next = checked(Samples + samples.Length / 2);
            stream.Write(MemoryMarshal.AsBytes(samples));
            Samples = next;
        }

        private static bool AllFinite(ReadOnlySpan<float> samples)
        {
            if (Vector.IsHardwareAccelerated)
            {
                // 絶対値が最大有限値以下なら、NaN と両符号の無限大をまとめて除外できる。
                var maximum = new Vector<float>(float.MaxValue);
                while (samples.Length >= Vector<float>.Count)
                {
                    if (!Vector.LessThanOrEqualAll(Vector.Abs(new Vector<float>(samples)), maximum))
                    {
                        return false;
                    }

                    samples = samples[Vector<float>.Count..];
                }
            }

            foreach (float value in samples)
            {
                if (!float.IsFinite(value))
                {
                    return false;
                }
            }

            return true;
        }

        internal void Flush() => stream.Flush(flushToDisk: true);

        public void Dispose() => stream.Dispose();
    }
}
