using System.IO;
using System.Runtime.InteropServices;
using static FFmpeg.AutoGen.ffmpeg;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Encoding.Native
{
    internal static unsafe class NativeEncodingError
    {
        internal static void CheckCapability(int result, string operation)
        {
            if (result == AVERROR(ENOMEM))
            {
                throw new OutOfMemoryException(Describe(result, operation));
            }
            if (result < 0)
            {
                throw new NotSupportedException(Describe(result, operation));
            }
        }

        internal static void Check(int result, string operation)
        {
            if (result < 0)
            {
                throw new IOException(Describe(result, operation));
            }
        }

        private static string Describe(int result, string operation)
        {
            byte* detail = stackalloc byte[256];
            av_strerror(result, detail, 256);
            return $"{operation}: {result} {Marshal.PtrToStringUTF8((nint)detail)}";
        }
    }
}
