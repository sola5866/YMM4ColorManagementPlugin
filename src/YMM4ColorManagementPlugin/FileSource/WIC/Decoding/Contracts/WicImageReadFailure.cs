using System.IO;

namespace YMM4ColorManagementPlugin.FileSource.WIC.Decoding.Contracts
{
    internal static class WicImageReadFailure
    {
        private const int SharingViolation = unchecked((int)0x80070020);
        private const int LockViolation = unchecked((int)0x80070021);

        internal static bool IsUnavailableFile(Exception error)
            => error is FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException
                || error is IOException && error.HResult is SharingViolation or LockViolation;

        internal sealed class Declined(string reason) : NotSupportedException(reason);

        // 標準 WIC に委ねられる場合だけを入口に伝える。
        internal sealed class StandardDecoderRequired(string reason, Exception? inner = null)
            : NotSupportedException(reason, inner);
    }
}
