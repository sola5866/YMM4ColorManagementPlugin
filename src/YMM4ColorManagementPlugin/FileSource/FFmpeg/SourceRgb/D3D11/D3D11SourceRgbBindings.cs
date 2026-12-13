using Vortice.Direct3D11;
using Vortice.DXGI;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Contracts;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Gpu.D3D11.Shaders;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Planning;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Gpu.D3D11
{
    /// <summary>
    /// 構成証明のレイアウトに対応する計算シェーダーと DXGI のビュー形式を確定する。
    /// </summary>
    internal static class D3D11SourceRgbBindings
    {
        internal static string GetShaderKey(IntegerSourceRgbConstruction construction) => construction.Layout switch
        {
            IntegerSourceRgbLayout.SemiPlanarYuv => VideoInputShaderKey.DecodedSemiPlanar,
            IntegerSourceRgbLayout.PackedYuv => VideoInputShaderKey.DecodedPackedYuv,
            IntegerSourceRgbLayout.PackedRgb => VideoInputShaderKey.DecodedPackedRgb,
            IntegerSourceRgbLayout.PlanarYuv => VideoInputShaderKey.DecodedPlanarYuv,
            IntegerSourceRgbLayout.PlanarRgb => VideoInputShaderKey.DecodedPlanarRgb,
            _ => throw new ArgumentOutOfRangeException(nameof(construction)),
        };

        internal static Format GetSeparatePlaneFormat(IntegerSourceRgbConstruction construction, int slot)
        {
            var component = construction.GetPlane(slot).Component;
            var container = construction.ContainerBits;
            return (construction.Layout, component, container) switch
            {
                (IntegerSourceRgbLayout.SemiPlanarYuv, DecodedPlaneComponent.Luma, 8) => Format.R8_UNorm,
                (IntegerSourceRgbLayout.SemiPlanarYuv, DecodedPlaneComponent.Luma, 16) => Format.R16_UNorm,
                (IntegerSourceRgbLayout.SemiPlanarYuv, DecodedPlaneComponent.ChromaBlueRedInterleaved, 8) => Format.R8G8_UNorm,
                (IntegerSourceRgbLayout.SemiPlanarYuv, DecodedPlaneComponent.ChromaBlueRedInterleaved, 16) => Format.R16G16_UNorm,
                (IntegerSourceRgbLayout.PackedRgb, _, 8) when construction.Source.Storage == DecodedPixelStorage.Bgra => Format.B8G8R8A8_UNorm,
                (IntegerSourceRgbLayout.PackedRgb or IntegerSourceRgbLayout.PackedYuv, _, 8) => Format.R8G8B8A8_UNorm,
                (IntegerSourceRgbLayout.PackedRgb or IntegerSourceRgbLayout.PackedYuv, _, 10) => Format.R10G10B10A2_UNorm,
                (IntegerSourceRgbLayout.PackedYuv, _, 16) => Format.R16G16B16A16_UNorm,
                (IntegerSourceRgbLayout.PlanarRgb or IntegerSourceRgbLayout.PlanarYuv, _, 8) => Format.R8_UInt,
                (IntegerSourceRgbLayout.PlanarRgb or IntegerSourceRgbLayout.PlanarYuv, _, 16) => Format.R16_UInt,
                _ => throw new InvalidOperationException("The integer plane has no compatible DXGI format."),
            };
        }

        // resources は t0 から順に、テクスチャーとそのビューを交互に保持する。
        internal static void ValidateSeparatePlaneViews(ID3D11Device device, IntegerSourceRgbConstruction construction,
            ID3D11ShaderResourceView[] views, ID3D11DeviceChild[] resources)
        {
            if (views.Length != construction.PlaneCount || resources.Length != 2 * views.Length)
            {
                throw new ArgumentException("The number of input planes does not match the integer layout.", nameof(views));
            }

            for (var slot = 0; slot < views.Length; slot++)
            {
                if (resources[2 * slot] is not ID3D11Texture2D texture
                    || !ReferenceEquals(resources[2 * slot + 1], views[slot]))
                {
                    throw new ArgumentException("The input plane resources are out of slot order.", nameof(resources));
                }

                var (_, width, height) = construction.GetPlane(slot);
                var format = GetSeparatePlaneFormat(construction, slot);
                DecodedGpuSurfaceViews.ValidateTexture(device, texture, format, width, height);
                DecodedGpuSurfaceViews.ValidateView(texture, views[slot], format);
            }
        }
    }
}
