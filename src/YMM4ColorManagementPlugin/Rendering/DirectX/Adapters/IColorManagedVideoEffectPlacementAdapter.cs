using YMM4ColorManagementPlugin.PluginApi.Color;
using YukkuriMovieMaker.Plugin.Effects;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Adapters
{
    /// <summary>選択されたエフェクトのアダプターが受け取る、プロジェクトと配置の任意の通知です。</summary>
    internal interface IColorManagedVideoEffectPlacementAdapter<TEffect> : IColorManagedVideoEffectAdapter<TEffect>
        where TEffect : class, IVideoEffect
    {
        /// <summary>
        /// 編集によって後続エフェクトの入力が変わり得るかを返します。
        /// 有効・無効の切り替え、追加、削除、並べ替えはホストが別に扱います。
        /// この呼び出しではモデルの更新や変更通知を行いません。
        /// </summary>
        bool MayChangeOutput(TEffect effect, string propertyName);

        /// <summary>
        /// 現在の配置を受け取ります。エフェクトが外されたときの値は null です。
        /// この契約を実装した場合は NotifyProjectColorContext に代わって呼び出されます。
        /// </summary>
        void NotifyPlacement(TEffect effect, VideoEffectPlacementContext? placement);
    }

    /// <summary>プロジェクト内で観測したエフェクトの配置を変更不可の値として保持します。</summary>
    internal sealed class VideoEffectPlacementContext
    {
        public VideoEffectPlacementContext(ProjectColorContext project, long revision, bool hasWorkingInput, bool includesFacePlacement)
        {
            ArgumentNullException.ThrowIfNull(project);
            if (revision <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(revision));
            }

            Project = project;
            Revision = revision;
            HasWorkingInput = hasWorkingInput;
            IncludesFacePlacement = includesFacePlacement;
        }

        public ProjectColorContext Project
        {
            get;
        }
        /// <summary>上流や配置の変更後に、世代が古い観測を破棄するために使います。</summary>
        public long Revision
        {
            get;
        }
        /// <summary>観測したすべての配置で、この位置の入力がプロジェクトのタイムラインカラースペースだと確認できた場合に有効です。</summary>
        public bool HasWorkingInput
        {
            get;
        }
        /// <summary>表情エフェクトの一覧に含まれる配置を少なくとも一つ観測した場合に有効です。</summary>
        public bool IncludesFacePlacement
        {
            get;
        }
        /// <summary>すべての配置で同じ入力色を事前に確定できる場合に、その RGB 記述を返します。</summary>
        public RgbColorDescription? KnownInputColor
        {
            get; init;
        }
        /// <summary>配置先の作業色または輝度設定が混在するときに有効です。この場合、Project は共通値を保持します。</summary>
        public bool HasMixedTimelineSettings
        {
            get; init;
        }
    }
}
