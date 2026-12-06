namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Planning.Formats
{
    /// <summary>Writer が所有する整数画素の格納形式です。正規化した符号化済み RGB は中核側の受け渡し契約です。</summary>
    internal sealed record PackedFrameLayout(int Width, int Height, int BitDepth, string PixelFormat, string Range, string Matrix)
    {
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public string? ChromaSiting
        {
            get; init;
        }
        public string ChromaLocation => ChromaSiting ?? WriterFormatCatalog.PixelFormat(PixelFormat).ChromaLocation;
        public string SamplingPolicy => ChromaSiting switch { "left" => "420-left-vertical-box", "topleft" => "420-topleft-point", _ => WriterFormatCatalog.PixelFormat(PixelFormat).SamplingPolicy };
        internal int BytesPerSample => BitDepth == 8 ? 1 : 2;
        internal int HorizontalSubsampling => WriterFormatCatalog.PixelFormat(PixelFormat).HorizontalSubsampling;
        internal int VerticalSubsampling => WriterFormatCatalog.PixelFormat(PixelFormat).VerticalSubsampling;
        internal int LumaSamples => checked(Width * Height);
        internal int ChromaSamples => checked((Width / HorizontalSubsampling) * (Height / VerticalSubsampling));
        internal int ByteCount => checked((LumaSamples + 2 * ChromaSamples) * BytesPerSample);
        internal string PlanarPixelFormat => PixelFormat == "rgb"
            ? (BitDepth == 8 ? "gbrp" : "gbrp10le")
            : PixelFormat + (BitDepth == 8 ? "p" : "p10le");
        internal void Validate()
        {
            if (BitDepth is not 8 and not 10 || PixelFormat is not "rgb" and not "yuv420" and not "yuv422" and not "yuv444"
                || Range is not "limited" and not "full" || Matrix is not "bt709" and not "bt2020nc" and not "gbr")
            {
                throw new FormatException("Unsupported packed frame format.");
            }

            if ((PixelFormat == "rgb") != (Matrix == "gbr"))
            {
                throw new FormatException("RGB output requires the identity matrix.");
            }

            if (ChromaSiting is not null && (PixelFormat != "yuv420" || ChromaSiting is not "left" and not "topleft"))
            {
                throw new FormatException("Unsupported codec chroma sampling position.");
            }

            if (Width <= 0 || Height <= 0 || Width % HorizontalSubsampling != 0 || Height % VerticalSubsampling != 0)
            {
                throw new FormatException($"{PixelFormat} requires width divisible by {HorizontalSubsampling} and height divisible by {VerticalSubsampling}.");
            }

            _ = ByteCount;
            _ = checked(LumaSamples * 4);
        }
    }
}
