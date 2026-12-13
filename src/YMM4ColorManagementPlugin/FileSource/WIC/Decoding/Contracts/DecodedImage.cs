// 取得結果と一緒にメモリ予約を引き渡し、このオブジェクトの破棄による二重返却を防ぐ。
using YMM4ColorManagementPlugin.FileSource.WIC.Execution.Memory;

namespace YMM4ColorManagementPlugin.FileSource.WIC.Decoding.Contracts
{
    internal enum AlphaMode
    {
        Opaque, Straight, Premultiplied
    }
    internal enum ImageDeviceColorModel
    {
        Rgb = 1, Cmyk = 2
    }
    internal enum ImageColorAuthority
    {
        EmbeddedIcc = 1, AssumedSrgb = 2
    }

    internal sealed record DecodedImageColorFacts(
        string Container, ImageColorAuthority Authority, byte[] IccProfile, string SdrEvidence,
        Guid SourcePixelFormat, int SampleDepth, AlphaMode SourceAlphaMode, Guid AcquisitionId)
    {
        internal PluginApi.ColorDpi? Dpi { get; init; }
        internal ImageDeviceColorModel ColorModel { get; init; } = ImageDeviceColorModel.Rgb;
        internal bool OriginalGray
        {
            get; init;
        }
        internal int OriginalIndexDepth
        {
            get; init;
        }
        internal ImageColorDeclarations? Declarations
        {
            get; init;
        }
    }

    internal sealed class DecodedImage(int width, int height, ushort[] pixels, DecodedImageColorFacts facts, ushort[]? separateAlpha = null) : IDisposable
    {
        internal int Width { get; } = width;
        internal int Height { get; } = height;
        internal ushort[] Samples { get; private set; } = pixels;
        internal DecodedImageColorFacts Facts { get; } = facts;
        internal ushort[]? SeparateAlpha { get; private set; } = separateAlpha;
        internal InputMemoryAllocation? MemoryClaim
        {
            get; set;
        }
        internal InputMemoryAllocation? TakeMemoryClaim()
        {
            var value = MemoryClaim;
            MemoryClaim = null;
            return value;
        }
        public void Dispose()
        {
            Samples = [];
            SeparateAlpha = null;
            MemoryClaim?.Dispose();
            MemoryClaim = null;
        }
    }
}
