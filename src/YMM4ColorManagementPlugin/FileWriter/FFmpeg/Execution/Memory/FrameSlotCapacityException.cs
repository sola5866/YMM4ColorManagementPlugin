using SharpGen.Runtime;
using Vortice.Direct3D11;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Execution.Memory
{
    /// <summary>投入前のスロット確保で容量不足を確認したときだけ、同じジョブをより少ない枚数で構築できます。</summary>
    internal sealed class FrameSlotCapacityException(string resource, int index, Exception inner)
        : Exception(resource, inner)
    {
        internal bool IsExtra => index > 0;

        internal static bool IsGpuCapacity(Exception error, ID3D11Device device)
            => error is SharpGenException { HResult: unchecked((int)0x8007000E) } && device.DeviceRemovedReason.Success;
    }
}
