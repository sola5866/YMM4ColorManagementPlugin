namespace YMM4ColorManagementPlugin.PluginApi.FileWriter
{
    /// <summary>書き出し開始時に固定した納品色、出力処理、輝度条件です。</summary>
    public readonly record struct ProjectOutputIntent(ColorSpace Space, ColorMapping Mapping,
        double SdrWhiteNits, double? TargetPeakNits);

    /// <summary>Writer が選んだ映像の色と、同じ操作の納品設定です。</summary>
    public readonly record struct ColorWriterSessionInfo(TimelineRgbSpace InputSpace, ColorSpace InputColor,
        ProjectOutputIntent ProjectOutput, double? TimelineHdrTargetPeakNits = null);
}
