using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration;

/// <summary>公開列挙の値から独立した GPU 番号。ビルド時の HLSL と描画時の定数で共有する。</summary>
internal static class GraphTransferSelectors
{
    // GraphSelectors.w の下位 3 ビットはマッピングに使用する。
    internal const int SourceIdentity = 8;
    internal const int TargetIdentity = 16;

    internal static int Get(TransferFunctionKind kind) => kind switch
    {
        TransferFunctionKind.Linear => 0,
        TransferFunctionKind.Srgb => 1,
        TransferFunctionKind.Pq => 2,
        TransferFunctionKind.Gamma => 3,
        TransferFunctionKind.Hlg => 4,
        TransferFunctionKind.Sampled => 5,
        TransferFunctionKind.Bt709 => 6,
        TransferFunctionKind.Bt709Scene => 7,
        TransferFunctionKind.HlgScene => 8,
        TransferFunctionKind.SonySLog3 => 9,
        TransferFunctionKind.FujifilmFLog2 => 10,
        TransferFunctionKind.AppleLog => 11,
        TransferFunctionKind.NikonNLog => 12,
        TransferFunctionKind.PanasonicVLog => 13,
        TransferFunctionKind.CanonLog3 => 14,
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };
}
