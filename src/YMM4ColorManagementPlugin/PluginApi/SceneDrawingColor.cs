namespace YMM4ColorManagementPlugin.PluginApi
{
    /// <summary>親が使う描画色と SDR の配置白です。カラースペースに含まれる基準白とは独立します。</summary>
    public readonly record struct SceneDrawingColor
    {
        public SceneDrawingColor(ColorSpace space, double sdrWhiteNits)
        {
            ArgumentNullException.ThrowIfNull(space);
            if (!double.IsFinite(sdrWhiteNits) || sdrWhiteNits <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(sdrWhiteNits));
            }

            Space = space;
            SdrWhiteNits = sdrWhiteNits;
        }

        public ColorSpace Space { get; }
        public double SdrWhiteNits { get; }
    }
}
