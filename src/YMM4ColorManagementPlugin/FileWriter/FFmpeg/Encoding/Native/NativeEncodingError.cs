using System.IO;
using System.Runtime.InteropServices;
using static FFmpeg.AutoGen.ffmpeg;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Encoding.Native
{
    internal static unsafe class NativeEncodingError
    {
        private const int FunctionNotImplemented = -40;

        internal static void CheckD3D11DeviceInitialization(int result)
        {
            const string operation = "D3D11VA device";
            // FFmpeg は D3D11 のビデオインターフェイスが取得できない場合もこの値を返す。
            if (result == AVERROR_UNKNOWN)
            {
                throw new NativeInputNotSupportedException(operation, Describe(result, operation));
            }

            CheckCapability(result, operation);
        }

        internal static void CheckCapability(int result, string operation)
        {
            if (result == AVERROR(ENOMEM))
            {
                throw new OutOfMemoryException(Describe(result, operation));
            }
            if (result == AVERROR(EINVAL) || result == AVERROR_OPTION_NOT_FOUND ||
                result == AVERROR_BSF_NOT_FOUND || result == AVERROR_MUXER_NOT_FOUND || result == FunctionNotImplemented)
            {
                // FFmpeg の Windows ビルドで -40 は ENOSYS。
                throw new NativeInputNotSupportedException(operation, Describe(result, operation));
            }

            Check(result, operation);
        }

        internal static void Rollback(Exception primary, Action cleanup)
        {
            try
            {
                cleanup();
            }
            catch (Exception failure)
            {
                throw new AggregateException("Direct video initialization and rollback failed.", primary, failure);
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
