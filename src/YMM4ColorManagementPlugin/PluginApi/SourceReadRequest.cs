namespace YMM4ColorManagementPlugin.PluginApi
{
    /// <summary>同じ読込みから取得する画素の精度です。</summary>
    public enum SourcePrecision
    {
        Native, Rgba32Float,
    }

    public readonly record struct SourceReadRequest(SourcePrecision Precision = SourcePrecision.Native);
}
