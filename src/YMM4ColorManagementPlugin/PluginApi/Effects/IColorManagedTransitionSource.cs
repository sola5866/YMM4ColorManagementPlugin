using YMM4ColorManagementPlugin.PluginApi.Color;

namespace YMM4ColorManagementPlugin.PluginApi.Effects
{
    /// <summary>YMM4 の標準の場面切り替えソースが、前後の画像のタイムラインカラースペースを受け取る任意契約です。</summary>
    internal interface IColorManagedTransitionSource
    {
        /// <summary>初回の Update の前と、タイムラインカラースペースまたは配置白が変わった更新の前に呼ばれます。</summary>
        /// <param name="workingColor">前後の入力画像と出力に共通のタイムラインカラースペースです。</param>
        /// <param name="sdrPlacementWhiteNits">白フラッシュなどの効果に使う SDR 配置白です。単位は nit です。</param>
        void SetWorkingColor(ResolvedRgbColor workingColor, double sdrPlacementWhiteNits);
    }
}
