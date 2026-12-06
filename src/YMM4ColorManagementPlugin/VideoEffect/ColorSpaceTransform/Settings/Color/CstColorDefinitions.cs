#if YMM4_CST_SHADER_GENERATOR || YMM4_CST_ADAPTER_WIRE
using YMM4ColorManagementPlugin.ColorModel.Presets;
#else
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Processing;
#endif

#if YMM4_CST_ADAPTER_WIRE

namespace YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter.ColorSettings
#else
namespace YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Settings.Color
#endif
{

    internal enum CstTransferRole
    {
        ReferenceWhite, Linear, Pq, Hlg, Scene
    }
    internal sealed record CstAxisDefinition(string Id, string Name, CstTransferRole Role = CstTransferRole.ReferenceWhite,
        bool Input = true, bool Output = true, bool Localized = false, double? ReferenceSignal = null, bool Selectable = true,
        bool UsePlacementSceneWhite = false);

    // CST の選択肢と対応する組み込み色定義への参照を固定する。
    // プロジェクトや画面の状態から独立しているため、ビルド時の生成処理でも同じ表を使える。
    internal static class CstColorDefinitions
    {
        internal static IReadOnlyList<CstAxisDefinition> Gamuts
        {
            get;
        } = Array.AsReadOnly(new CstAxisDefinition[] {
            new("smpte170m-d65", "BT.601 (525)"), new("bt470bg-d65", "BT.601 (625)"),
            new("bt709-d65", "BT.709"), new("p3-d65", "P3 D65"), new("bt2020-d65", "BT.2020"),
            new("sony-s-gamut3-cine-d65", "S-Gamut3.Cine", Output: false),
            new("sony-s-gamut3-d65", "S-Gamut3", Output: false),
            new("panasonic-v-gamut-d65", "V-Gamut", Output: false),
            new("canon-cinema-gamut-d65", "Cinema Gamut", Output: false) });
        internal static IReadOnlyList<CstAxisDefinition> Transfers
        {
            get;
        } = Array.AsReadOnly(new CstAxisDefinition[] {
            new("linear", "Linear", CstTransferRole.Linear), new("srgb", "sRGB"), new("bt709", "BT.709", Selectable: false),
            new("gamma-2.2", "Gamma 2.2"), new("gamma-2.4", "Gamma 2.4"), new("gamma", "Gamma"),
            new("pq", "PQ", CstTransferRole.Pq), new("hlg", "HLG", CstTransferRole.Hlg),
            new("hlg-scene", "SceneHlgName", CstTransferRole.Scene, Output: false, Localized: true, ReferenceSignal: .75),
            new("bt709-scene", "SceneBt709Name", CstTransferRole.Scene, Output: false, Localized: true, ReferenceSignal: 1),
            new("sony-s-log3", "S-Log3", CstTransferRole.Scene, Output: false,
                ReferenceSignal: 0.5960273436901234, UsePlacementSceneWhite: true),
            new("fujifilm-f-log2", "F-Log2", CstTransferRole.Scene, Output: false,
                ReferenceSignal: 0.5682193704444426, UsePlacementSceneWhite: true),
            new("apple-log", "Apple Log", CstTransferRole.Scene, Output: false,
                ReferenceSignal: 0.6945529830551911, UsePlacementSceneWhite: true),
            new("nikon-n-log", "N-Log", CstTransferRole.Scene, Output: false,
                ReferenceSignal: 0.6050830889540567, UsePlacementSceneWhite: true),
            new("panasonic-v-log", "V-Log", CstTransferRole.Scene, Output: false,
                ReferenceSignal: 0.5991177001581459, UsePlacementSceneWhite: true),
            new("canon-log-3", "Canon Log 3", CstTransferRole.Scene, Output: false,
                ReferenceSignal: 0.5802777942163708, UsePlacementSceneWhite: true) });
        internal static CstAxisDefinition? Transfer(string? id) => Transfers.FirstOrDefault(x => x.Id == id);
        internal static bool HasRole(string id, CstTransferRole role) => Transfer(id)?.Role == role;
        internal static double? AutomaticSceneWhite(string? transfer, double? inputWhite, double? placementWhite)
            => Transfer(transfer) is { UsePlacementSceneWhite: true } ? placementWhite : inputWhite;

        internal static bool IsAllowed(string? gamut, string? transfer, bool input)
        {
            var primaries = Gamuts.FirstOrDefault(axis => axis.Id == gamut);
            var curve = Transfer(transfer);
            return primaries is not null && curve is not null
                && (input ? primaries.Input && curve.Input : primaries.Output && curve.Output)
                && (curve.Role != CstTransferRole.Hlg || SupportsHlg(primaries.Id));
        }

        private static bool SupportsHlg(string gamut)
        {
#if YMM4_CST_SHADER_GENERATOR || YMM4_CST_ADAPTER_WIRE
            return SharedColorPresetCatalog.SupportsHlg(gamut);
#else
            return CstCoefficients.Shared.Value.Gamuts.TryGetValue(gamut, out var coefficients)
                && coefficients.HlgLuma is not null;
#endif
        }

        internal static string? DisplayName(string id)
        {
            var definition = Gamuts.Concat(Transfers).FirstOrDefault(x => x.Id == id);
#if YMM4_CST_SHADER_GENERATOR || YMM4_CST_ADAPTER_WIRE
            return definition?.Name;
#else
            return definition is null ? null : definition.Localized ? Localization.ColorSpaceTransformResources.Get(definition.Name) : definition.Name;
#endif
        }
    }
}
