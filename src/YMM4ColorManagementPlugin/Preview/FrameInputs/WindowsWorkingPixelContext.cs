// 共通作業 RGB の画素値 1 を 100 nit として扱う。
namespace YMM4ColorManagementPlugin.Preview.FrameInputs
{
    internal static class WindowsWorkingPixelContext
    {
        public static CanonicalDescriptor Canonical { get; } = new();
        internal sealed class CanonicalDescriptor
        {
            public double UnitNits => 100;
        }
    }
}
