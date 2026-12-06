// Direct2D が受理できる浮動小数点精度を経路ごとの優先順で設定する。作業 RGB で FP32 が必須なら未対応を通知する。
using Vortice.Direct2D1;

namespace YMM4ColorManagementPlugin.Preview.ColorManagement.Adapter.Managed.Rendering
{
    internal static class WindowsD2D1FloatPrecision
    {
        internal static void RequireFloat32(ID2D1Effect effect, ID2D1DeviceContext6 context)
        {
            if (!TrySet(effect, context, BufferPrecision.PerChannel32Float))
            {
                throw new NotSupportedException("Working RGB display requires an actual FP32 intermediate.");
            }
        }
        public static BufferPrecision? SetHighestSupported(ID2D1Effect effect, ID2D1DeviceContext6 context) =>
            SetFirst(effect, context, BufferPrecision.PerChannel32Float, BufferPrecision.PerChannel16Float);

        public static BufferPrecision? SetCanonicalWorking(ID2D1Effect effect, ID2D1DeviceContext6 context) =>
            SetFirst(effect, context, BufferPrecision.PerChannel16Float, BufferPrecision.PerChannel32Float);

        private static BufferPrecision? SetFirst(ID2D1Effect effect, ID2D1DeviceContext6 context, BufferPrecision first, BufferPrecision second) =>
            TrySet(effect, context, first) ? first : TrySet(effect, context, second) ? second : null;

        private static bool TrySet(ID2D1Effect effect, ID2D1DeviceContext6 context, BufferPrecision value)
        {
            if (!context.IsBufferPrecisionSupported(value))
            {
                return false;
            }

            try
            {
                effect.SetValue((int)Property.Precision, value);
                return true;
            }
            catch (SharpGen.Runtime.SharpGenException ex) when (ex.HResult == unchecked((int)0x80070057)) { return false; }
        }
    }
}
