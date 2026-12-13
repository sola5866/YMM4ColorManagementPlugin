using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.OutputProcessing.Gpu.D3D11
{
    /// <summary>GPU へ送信する前に、必要な D3D11 の機能と型付き UAV の対応状況を確認します。</summary>
    internal static class GpuOutputRuntimeCapabilities
    {
        internal const string Policy = "d3d11-runtime-capabilities-and-resource-creation-v2";

        internal static bool HasRequired(ID3D11Device device, out string reason)
        {
            if (device.FeatureLevel < FeatureLevel.Level_11_0)
            {
                reason = "d3d11-feature-level-below-11_0";
                return false;
            }
            if (!HasFormatSupport(device, Format.R32G32B32A32_Float,
                FormatSupport.Texture2D | FormatSupport.ShaderLoad | FormatSupport.TypedUnorderedAccessView,
                FormatSupport2.UnorderedAccessViewTypedStore, out reason))
            {
                return false;
            }

            // Raw UAV とステージングは形式別の Typed Store を使わない。
            // 初回投入前に GpuPackingStage と GpuReadbackSlot が実寸で生成して対応を確認する。
            reason = Policy;
            return true;
        }

        internal static bool SupportsP010(ID3D11Device device)
        {
            const FormatSupport access = FormatSupport.Texture2D | FormatSupport.TypedUnorderedAccessView;
            const FormatSupport2 store = FormatSupport2.UnorderedAccessViewTypedStore;
            try
            {
                return (device.CheckFormatSupport(Format.P010) & FormatSupport.Texture2D) != 0
                    && HasFormatSupport(device, Format.R16_UNorm, access, store, out _)
                    && HasFormatSupport(device, Format.R16G16_UNorm, access, store, out _);
            }
            catch (SharpGen.Runtime.SharpGenException)
            {
                device.DeviceRemovedReason.CheckError();
                return false;
            }
        }

        internal static void Require(ID3D11Device device)
        {
            if (!HasRequired(device, out var reason))
            {
                throw new GpuOutputCapabilityException(reason);
            }
        }

        private static bool HasFormatSupport(ID3D11Device device, Format format, FormatSupport required, FormatSupport2 required2, out string reason)
        {
            var actual = device.CheckFormatSupport(format);
            if ((actual & required) != required)
            {
                reason = $"d3d11-format-capability-missing:{format}:required=0x{(int)required:X}:actual=0x{(int)actual:X}";
                return false;
            }
            var actual2 = device.CheckFeatureFormatSupport2(format);
            if ((actual2 & required2) == required2)
            {
                reason = Policy;
                return true;
            }
            reason = $"d3d11-format-capability2-missing:{format}:required=0x{(int)required2:X}:actual=0x{(int)actual2:X}";
            return false;
        }
    }
}
