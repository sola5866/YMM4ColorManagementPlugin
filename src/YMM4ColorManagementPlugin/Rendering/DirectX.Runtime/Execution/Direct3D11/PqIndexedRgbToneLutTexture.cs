using Vortice.Direct3D11;
using Vortice.DXGI;
#if YMM4_CST_STANDALONE
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Processing;
#else
using YMM4ColorManagementPlugin.Rendering.DirectX.Transforms;
#endif

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Direct3D11
{
    internal static class PqIndexedRgbToneLutTexture
    {
        internal static ID3D11ShaderResourceView CreateView(ID3D11Device device, PqIndexedRgbToneLut lut)
        {
            const Format format = Format.R16G16B16A16_Float;
            const FormatSupport required = FormatSupport.Texture3D | FormatSupport.ShaderSample;
            if ((device.CheckFormatSupport(format) & required) != required)
            {
                throw new NotSupportedException("cst-tone-lut-texture-format");
            }

            int n = lut.Size;
            // CreateTexture3D が同期的に初期データを読み込む間だけ固定する。
            var pixels = lut.PinPixels();
            ID3D11Texture3D texture;
            try
            {
                texture = device.CreateTexture3D(new Texture3DDescription(format, n, n, n, mipLevels: 1,
                    bindFlags: BindFlags.ShaderResource, usage: ResourceUsage.Immutable),
                    [new SubresourceData(pixels.AddrOfPinnedObject(), n * 8, n * n * 8)]);
            }
            finally { pixels.Free(); }
            using (texture)
            {
                return device.CreateShaderResourceView(texture);
            }
        }

        internal static ID3D11SamplerState CreateSampler(ID3D11Device device)
            => device.CreateSamplerState(new SamplerDescription(Filter.MinMagMipLinear, TextureAddressMode.Clamp));
    }
}
