using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.Color;
namespace YMM4ColorManagementPlugin.PluginApi.Effects
{
    /// <summary>Update 前に画素表現を選ぶためのオプションの宣言です。実行資源を保持しません。
    /// 実装はこの時点で Update、観測値の公開、ネイティブ資源の取得を行いません。
    /// null を返した場合は、従来のローカルな選択に任せます。</summary>
    internal interface IEffectFramePlanningParticipant : IEffectFrameFormatParticipant
    {
        EffectFramePlanningDeclaration? DescribeFormats(EffectFramePlanningContext context);
    }

    /// <summary>計画に使う値です。Geometry と Definitions からフレームへのアクセス権限は得られません。
    /// DescribeFormats が戻った後に、このコンテキストを保持しないでください。</summary>
    internal sealed record EffectFramePlanningContext(
        FrameStamp Frame,
        ExecutionContextStamp Context,
        EffectFramePlanningGeometry Geometry,
        EffectColorDescription? ActualInput,
        EffectColorState CurrentColorState,
        ColorEncoding ProjectProcessingEncoding,
        ManagedEffectProcessingSemantics ProjectProcessingSemantics,
        IColorDefinitionView Definitions,
        double? ProjectInputWhiteNits = null,
        ManagedEffectProjectColorContext? ProjectOutputContext = null);

    internal sealed record EffectFramePlanningGeometry(FrameBounds SemanticBounds, FrameBounds DrawingBounds,
        FrameBounds LayoutBounds, FrameBounds RasterBounds, StorageDimensions Storage,
        PixelFormat PixelFormat, DrawPrecision Precision, bool IsPremultiplied);

    /// <summary>ある入力表現でエフェクトの処理意図を維持できる出力候補です。</summary>
    internal sealed record EffectFramePlanningOption(EffectFrameRequest Input, EffectFrameFormats Outputs);

    internal sealed class EffectFramePlanningDeclaration
    {
        public string ConditionsFingerprint
        {
            get;
        }
        public IReadOnlyList<EffectFramePlanningOption> Options
        {
            get;
        }
        public EffectColorState? PredictedOutputState
        {
            get;
        }
        public bool PreservesGeometryAndStorage
        {
            get;
        }
        /// <summary>入力の物理的な表現が不明でも、すべての候補が有効なことを示します。
        /// この宣言では CurrentColorState を使えますが、ActualInput の存在は前提にできません。</summary>
        public bool InputRepresentationIndependent
        {
            get;
        }

        public EffectFramePlanningDeclaration(string conditionsFingerprint,
            IEnumerable<EffectFramePlanningOption> options,
            EffectColorState? predictedOutputState, bool preservesGeometryAndStorage,
            bool inputRepresentationIndependent = false)
        {
            if (string.IsNullOrWhiteSpace(conditionsFingerprint))
            {
                throw new ArgumentException("A declaration needs its effective conditions.", nameof(conditionsFingerprint));
            }

            ArgumentNullException.ThrowIfNull(options);
            var copy = options.ToArray();
            if (copy.Length == 0 || copy.Any(o => o is null || o.Input is null || o.Outputs is null))
            {
                throw new ArgumentException("An input and its output alternatives are required.", nameof(options));
            }

            ConditionsFingerprint = conditionsFingerprint;
            Options = Array.AsReadOnly(copy);
            PredictedOutputState = predictedOutputState;
            PreservesGeometryAndStorage = preservesGeometryAndStorage;
            InputRepresentationIndependent = inputRepresentationIndependent;
        }
    }
}
