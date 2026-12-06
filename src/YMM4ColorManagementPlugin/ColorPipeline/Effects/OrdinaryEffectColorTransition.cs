using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.ColorPipeline.Effects
{
    /// <summary>通常のエフェクト処理で変わる内容の範囲とピーク輝度の把握状態を更新します。
    /// 宣言済みの符号化、処理用の画素表現、適用済みのマッピング履歴は引き継ぎます。</summary>
    internal static class OrdinaryEffectColorTransition
    {
        internal static EffectColorState Advance(EffectColorState previous, EffectExecutionStamp effect)
        {
            ArgumentNullException.ThrowIfNull(previous);
            if (!effect.IsValid)
            {
                throw new ArgumentException("An issued effect execution is required.", nameof(effect));
            }

            var content = previous.Content;
            var luminance = content.Luminance;
            return new(previous.ProcessingEncoding,
                new(content.Fingerprint + "/ordinary/" + effect.OperationGeneration + ":" + effect.ContextGeneration,
                    content.Encoding, false, checked(content.Generation + 1), luminance is null ? null
                        : new(luminance.ReferenceWhiteNits, luminance.NominalPeakNits)),
                previous.MappingHistory, effect.ContextGeneration, previous.ProcessingSemantics, previous.InputInterpretation.MarkModified());
        }
    }
}
