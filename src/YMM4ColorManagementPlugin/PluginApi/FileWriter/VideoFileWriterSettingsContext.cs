using YMM4ColorManagementPlugin.PluginApi.Color;

namespace YMM4ColorManagementPlugin.PluginApi.FileWriter
{
    /// <summary>一つの設定画面からプロジェクトへアクセスするための参照です。呼び出しごとにホストとの接続を再検証します。</summary>
    internal sealed class VideoFileWriterSettingsContext
    {
        private readonly Action requireCurrent;
        private readonly Func<ProjectColorContext> getProjectColor;

        internal VideoFileWriterSettingsContext(Action requireCurrent, Func<ProjectColorContext> getProjectColor)
        {
            ArgumentNullException.ThrowIfNull(requireCurrent);
            ArgumentNullException.ThrowIfNull(getProjectColor);
            this.requireCurrent = requireCurrent;
            this.getProjectColor = getProjectColor;
        }

        public ProjectColorContext GetProjectColor()
        {
            requireCurrent();
            var result = getProjectColor();
            requireCurrent();
            return result;
        }

    }
}
