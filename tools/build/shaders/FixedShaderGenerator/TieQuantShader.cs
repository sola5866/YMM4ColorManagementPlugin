using YMM4ColorManagementPlugin.FileWriter.FFmpeg.OutputProcessing.Gpu.D3D11.Packing;

namespace YMM4ColorManagementPlugin.FixedShaderGenerator
{
    // 実行時と同じ定数バッファーと Quantize を使い、半整数の切り上げと P010 のビット位置を検査する。
    internal static class TieQuantShader
    {
        internal const string Source = GpuPackingShaderSource.General + """

[numthreads(1,1,1)]
void TieQuant(uint3 id : SV_DispatchThreadID)
{
    Output.Store4(0, uint4(
        Quantize((100.5-64)/876, false), Quantize((101.5-64)/876, false),
        Quantize((500.5-512)/896, true), Quantize((501.5-512)/896, true)));
}
""";
    }
}
