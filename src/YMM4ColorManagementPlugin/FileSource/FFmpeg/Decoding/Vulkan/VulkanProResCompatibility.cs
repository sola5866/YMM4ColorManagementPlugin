using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Gpu.Vulkan
{
    internal readonly record struct VideoInputAdapterId(uint VendorId, uint DeviceId);

    internal static unsafe class VulkanProResCompatibility
    {
        private const uint TokenQuery = 0x0008;
        private const int ErrorNoToken = 1008;
        private const uint MediumIntegrity = 0x2000;
        private enum TokenInformationClass { IntegrityLevel = 25, IsAppContainer = 29 }

        // UHD 770 の制限環境では FFmpeg の最初の画像確保中にアクセス違反が起きる。
        // 共有可否の照会や復号失敗後の CPU 切替では遅いため、デバイス作成前に判定する。
        internal static bool CanAttempt(VideoInputAdapterId adapter) =>
            adapter is not { VendorId: 0x8086, DeviceId: 0xA780 } || InspectCurrentToken().AllowsVulkan;

        internal readonly record struct TokenState(bool NoImpersonation, bool? AppContainer, uint? Integrity)
        {
            internal bool AllowsVulkan => NoImpersonation && AppContainer == false && Integrity >= MediumIntegrity;
        }

        internal static TokenState InspectCurrentToken()
        {
            // 偽装中はプロセストークンだけでは実行条件を確定できない。
            // 匿名偽装やアクセス拒否を「スレッドトークンなし」と扱わない。
            if (OpenThreadToken(GetCurrentThread(), TokenQuery, true, out var threadToken))
            {
                threadToken.Dispose();
                return default;
            }
            if (Marshal.GetLastPInvokeError() != ErrorNoToken
                || !OpenProcessToken(GetCurrentProcess(), TokenQuery, out var processToken))
            {
                return default;
            }

            using (processToken)
            {
                uint appContainer;
                if (!GetTokenInformation(processToken, TokenInformationClass.IsAppContainer,
                    &appContainer, sizeof(uint), out var size) || size != sizeof(uint) || appContainer > 1)
                {
                    return default;
                }

                return new(true, appContainer != 0, ReadIntegrity(processToken));
            }
        }

        private static uint? ReadIntegrity(SafeAccessTokenHandle token)
        {
            // TOKEN_MANDATORY_LABEL の後ろに整合性 SID (S-1-16-RID) が返る。
            // ポインターと SID の形式が返却範囲内で確認できた場合だけ RID を読む。
            const int capacity = 128;
            const int sidSize = 12;
            byte* buffer = stackalloc byte[capacity];
            if (!GetTokenInformation(token, TokenInformationClass.IntegrityLevel, buffer, capacity, out var size)
                || size < sizeof(nint) * 2 + sidSize || size > capacity)
            {
                return null;
            }

            ReadOnlySpan<byte> mandatoryLabelPrefix = [1, 1, 0, 0, 0, 0, 0, 16];
            var sid = *(byte**)buffer;
            if (sid < buffer + sizeof(nint) * 2 || sid > buffer + size - sidSize
                || !new ReadOnlySpan<byte>(sid, mandatoryLabelPrefix.Length).SequenceEqual(mandatoryLabelPrefix))
            {
                return null;
            }
            return System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(new ReadOnlySpan<byte>(sid + 8, 4));
        }

        [DllImport("kernel32.dll")] private static extern nint GetCurrentThread();
        [DllImport("kernel32.dll")] private static extern nint GetCurrentProcess();
        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool OpenThreadToken(nint thread, uint access, bool openAsSelf, out SafeAccessTokenHandle token);
        [DllImport("advapi32.dll")]
        private static extern bool OpenProcessToken(nint process, uint access, out SafeAccessTokenHandle token);
        [DllImport("advapi32.dll")]
        private static extern bool GetTokenInformation(SafeAccessTokenHandle token, TokenInformationClass information,
            void* buffer, uint length, out uint returned);
    }
}
