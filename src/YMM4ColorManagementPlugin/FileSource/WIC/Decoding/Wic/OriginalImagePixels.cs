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
        public int Width
        {
            get;
        }
        public int Height
        {
            get;
        }
        public ImageDeviceColorModel Model => facts.ColorModel;
        public int SampleDepth => facts.SampleDepth;
        public int OriginalIndexDepth => facts.OriginalIndexDepth;
        public bool OriginalGray => facts.OriginalGray;
        public AlphaMode SampleAlpha => Current.SampleAlpha;
        public AlphaMode OriginalAlpha => facts.SourceAlphaMode;
        public Guid AcquisitionId => facts.AcquisitionId;
        internal int IccByteLength => facts.IccProfile.Length;
        internal byte[] CopyIcc()
        {
            _ = Current;
            return (byte[])facts.IccProfile.Clone();
        }
        // 取得時に保持した借用を使う。Dispose 後は画素の読み取りができない。
        public ReadOnlyMemory<ushort> Samples => Current.Samples;
        public ReadOnlyMemory<ushort> SeparateAlpha => Current.SeparateAlpha;
        public void Dispose() => Interlocked.Exchange(ref image, null)?.Dispose();
    }
}
