using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.Frames;

namespace YMM4ColorManagementPlugin.PluginApi.Effects
{
    /// <summary>完了したプレビュー Update の入力情報を表示する処理器向けのオプション機能です。</summary>
    internal interface IVideoEffectPreviewInputSource
    {
        /// <summary>同じエフェクトモデルの処理器には、同じ観測先を返します。</summary>
        IVideoEffectPreviewInputObserver PreviewInputObserver
        {
            get;
        }
    }

    internal interface IVideoEffectPreviewInputObserver
    {
        /// <summary>
        /// 成功した一回のプレビュー Update で、このエフェクトに対して観測した入力を受け取ります。
        /// 入れ子のタイムラインや複数回の適用を含みます。空の一覧は以前の入力情報を消去します。
        /// コールバックは描画スレッドから呼ばれる場合があります。UI 更新は必要に応じて UI スレッドへ転送します。
        /// </summary>
        void OnPreviewInputs(FrameStamp preview, long placementRevision, IReadOnlyList<VideoEffectPreviewInput> inputs);
    }

    /// <summary>エフェクトが受け取った入力の CPU メタデータです。GPU 上の画素へのアクセス権限は含みません。</summary>
    internal sealed record VideoEffectPreviewInput(EffectColorState ColorState, ProjectColorContext Project,
        IColorDefinitionView Definitions, ColorEncoding PixelEncoding, PixelEncoding Pixels, RgbColorSemantics PixelSemantics)
    {
        internal IccRgbProfile? IccProfile { get; init; }
    }
}
