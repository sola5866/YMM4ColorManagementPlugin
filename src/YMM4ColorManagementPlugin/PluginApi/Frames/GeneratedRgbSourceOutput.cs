namespace YMM4ColorManagementPlugin.PluginApi.Frames
{
    /// <summary>
    /// 図形・立ち絵・外部文字の描画ソースが、今回の画像と色を通知します。
    /// 同じ画像を再利用する場合も、ネイティブの Update が終わるたびに新しい通知を発行します。
    /// 次の Update まで同じ通知を返し、初回の発行までは null を返します。
    /// </summary>
    internal interface IGeneratedRgbSource
    {
        GeneratedRgbSourceOutput? CurrentRgbOutput
        {
            get;
        }
    }

    /// <summary>描画バックエンドが発行した画像の識別情報です。これだけで画像の所有権は移りません。</summary>
    internal interface IGeneratedRgbImageIdentity
    {
    }

    /// <summary>
    /// 完了した一回の Update の色と画像を識別する情報です。画像はソースが所有し、
    /// 次の Update または破棄まで出力を利用可能にします。ホストは現在のデバイス上で画素をスナップショットに取り、
    /// その結果をエフェクトに渡します。
    /// </summary>
    internal sealed class GeneratedRgbSourceOutput
    {
        private GeneratedRgbSourceOutput(long revision, IGeneratedRgbImageIdentity? imageIdentity, SourceRgbDescription? color, bool isEmpty)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(revision);
            Revision = revision;
            ImageIdentity = imageIdentity;
            Color = color;
            IsEmpty = isEmpty;
        }

        public GeneratedRgbSourceOutput(long revision, IGeneratedRgbImageIdentity imageIdentity, SourceRgbDescription color)
            : this(revision, imageIdentity ?? throw new ArgumentNullException(nameof(imageIdentity)),
                color ?? throw new ArgumentNullException(nameof(color)), false)
        {
        }

        /// <summary>
        /// 透明出力を公開します。ネイティブソースが引き続き画像を公開する場合は、その識別情報を渡します。
        /// </summary>
        public static GeneratedRgbSourceOutput Empty(long revision, IGeneratedRgbImageIdentity? imageIdentity = null, bool suppressEffects = false)
            => new(revision, imageIdentity, null, true) { SuppressEffects = suppressEffects };

        /// <summary>ソースのインスタンスの生存期間全体で、常に増加する正のカウンターです。</summary>
        public long Revision
        {
            get;
        }

        /// <summary>
        /// ソースの標準 Output プロパティで返す画像の識別情報です。
        /// </summary>
        public IGeneratedRgbImageIdentity? ImageIdentity
        {
            get;
        }

        /// <summary>アルファ乗算済み RGB の描画結果に対応する色情報です。null は透明出力に限ります。</summary>
        public SourceRgbDescription? Color
        {
            get;
        }

        public bool IsEmpty
        {
            get;
        }

        internal ColorImageInfo? ImageInfo { get; init; }

        internal bool SuppressEffects { get; init; }
    }
}
