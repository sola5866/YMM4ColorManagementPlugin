namespace YMM4ColorManagementPlugin.PluginApi.Effects
{
    /// <summary>線形光の値に対して出力に適用した一回の色マッピングを記述します。</summary>
    internal sealed record EffectOutputMapping
    {
        public EffectOutputMapping(string id, bool sourcePeakStillApplies, ManagedEffectContentLuminance? contentLuminance = null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(id);
            Id = id;
            SourcePeakStillApplies = sourcePeakStillApplies;
            ContentLuminance = contentLuminance;
        }

        public string Id
        {
            get;
        }
        public bool SourcePeakStillApplies
        {
            get;
        }
        /// <summary>マッピングによって新たに確定したコンテンツ輝度の情報です。値を供給する場合だけ設定します。</summary>
        public ManagedEffectContentLuminance? ContentLuminance
        {
            get;
        }
    }
}
