namespace YMM4ColorManagementPlugin.ColorModel.Mathematics
{
    /// <summary>入出力の黒とピークを nit で保持します。肩部の係数には入力の黒を 0、ピークを 1 とする PQ 座標を使います。</summary>
    internal readonly record struct Bt2390ToneMappingParameters(
        double SourcePeakNits,
        double TargetPeakNits,
        double SourceBlackNits,
        double TargetBlackNits,
        double SourceBlackPq,
        double SourcePeakPq,
        double MinimumLuminance,
        double MaximumLuminance,
        double KneeStart)
    {
        /// <summary>正規化した PQ 区間で、入力ピークから出力ピークまでの差を返します。</summary>
        public double CompressionDelta => 1 - MaximumLuminance;
    }
}
