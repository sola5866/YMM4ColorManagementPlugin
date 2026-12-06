namespace YMM4ColorManagementPlugin.PluginApi
{
    /// <summary>現在の RGB 符号値を解釈するための色です。</summary>
    public abstract record FrameColor
    {
        private protected FrameColor()
        {
        }
    }

    public sealed record RgbFrameColor : FrameColor
    {
        public RgbFrameColor(ColorSpace colorSpace)
            => ColorSpace = colorSpace ?? throw new ArgumentNullException(nameof(colorSpace));

        public ColorSpace ColorSpace
        {
            get;
        }
    }

    public sealed record IccRgbFrameColor : FrameColor
    {
        public IccRgbFrameColor(IccRgbProfile profile, LuminanceDefinition luminance)
        {
            ArgumentNullException.ThrowIfNull(profile);
            ArgumentNullException.ThrowIfNull(luminance);
            if (luminance.ReferenceWhiteNits != luminance.LinearUnitNits)
            {
                throw new ArgumentException("ICC の基準白と線形単位は一致する必要があります。", nameof(luminance));
            }

            Profile = profile;
            Luminance = luminance;
        }

        public IccRgbProfile Profile
        {
            get;
        }
        public LuminanceDefinition Luminance
        {
            get;
        }
    }
}
