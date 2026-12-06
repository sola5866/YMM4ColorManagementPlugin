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

        // 原画リーダーの例外型を保ち、標準 WIC に委ねられる失敗だけを入口に伝える。
        internal static T UseStandardWic<T>(T error) where T : Exception
        {
            error.Data[typeof(WicImageReadFailure)] = true;
            return error;
        }

        internal static bool RequiresStandardWic(Exception error)
            => error.Data.Contains(typeof(WicImageReadFailure));
    }
}
