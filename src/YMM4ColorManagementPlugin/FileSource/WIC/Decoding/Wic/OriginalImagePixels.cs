using YMM4ColorManagementPlugin.FileSource.WIC.Decoding.Contracts;

namespace YMM4ColorManagementPlugin.FileSource.WIC.Decoding.Wic
{
    internal sealed class OriginalImagePixels : IDisposable
    {
        private WicImageReader.Lease? image;
        private readonly DecodedImageColorFacts facts;
        internal OriginalImagePixels(WicImageReader.Lease image, DecodedImageColorFacts facts)
        {
            this.image = image;
            this.facts = facts;
            Width = image.Width;
            Height = image.Height;
        }

        private WicImageReader.Lease Current => image ?? throw new ObjectDisposedException(nameof(OriginalImagePixels));
        internal DecodedImageColorFacts Facts => facts;
        public int Width
        {
            get;
        }
        public int Height
        {
            get;
        }
        public string Model => facts.ColorModel.ToString(); public int SampleDepth => facts.SampleDepth;
        public int OriginalIndexDepth => facts.OriginalIndexDepth; public bool OriginalGray => facts.OriginalGray;
        public string SampleAlpha => Current.SampleAlpha.ToString(); public string OriginalAlpha => facts.SourceAlphaMode.ToString();
        public Guid AcquisitionId => facts.AcquisitionId;
        public ReadOnlyMemory<byte> Icc
        {
            get
            {
                _ = Current;
                return facts.IccProfile;
            }
        }
        // 取得時に保持した借用を使う。Dispose 後は画素の読み取りができない。
        public ReadOnlyMemory<ushort> Samples => Current.Samples;
        public ReadOnlyMemory<ushort> SeparateAlpha => Current.SeparateAlpha;
        public void Dispose() => Interlocked.Exchange(ref image, null)?.Dispose();
    }
}
