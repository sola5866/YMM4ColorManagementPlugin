using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.Bindings.ImageAcquisition;

namespace YMM4ColorManagementPlugin.PluginApi.FileSource
{
    /// <summary>原画を取得できないため、標準デコーダーに画像の生成を委ねます。</summary>
    public sealed class OriginalImageRequiresStandardDecoderException(string reason, Exception? inner = null)
        : Exception(reason, inner);

    public enum OriginalImageColorKind
    {
        EmbeddedIcc = 1, AssumedSrgb = 2
    }

    /// <summary>配置や SDR 白輝度の適用前の色の出所です。ICC は取得時のバイト列を保持します。</summary>
    public sealed class OriginalImageSourceColor
    {
        internal const int ResolutionVersion = 1;
        private readonly byte[] icc;
        public OriginalImageColorKind Kind
        {
            get;
        }
        public int IccByteLength => icc.Length;
        /// <summary>埋め込み ICC を複製します。ホストは変換前に色モデルとプロファイルの内容を照合します。</summary>
        public OriginalImageSourceColor(byte[] profile)
        {
            ArgumentNullException.ThrowIfNull(profile);
            if (profile.Length is < 132 or > 16 * 1024 * 1024)
            {
                throw new ArgumentException("original-image-icc-size");
            }

            icc = (byte[])profile.Clone();
            Kind = OriginalImageColorKind.EmbeddedIcc;
        }
        /// <summary>ICC がなく、RGB を sRGB と仮定する場合に使います。</summary>
        public static OriginalImageSourceColor AssumedSrgb { get; } = new();

        private OriginalImageSourceColor()
        {
            icc = [];
            Kind = OriginalImageColorKind.AssumedSrgb;
        }

        public byte[] CopyIccBytes() => (byte[])icc.Clone();
    }

    /// <summary>同じ取得を識別する空でない ID と、格納された標本の意味です。
    /// SampleDepth は元の成分のビット数（8 または 16）、OriginalIndexDepth は非索引画像では 0 です。</summary>
    public sealed record OriginalImageDescription(int Width, int Height, ImageDeviceColorModel Model,
        int SampleDepth, int OriginalIndexDepth, bool OriginalGray, AlphaMode SampleAlpha,
        Guid AcquisitionId, OriginalImageSourceColor SourceColor)
    {
        /// <summary>元画像の解像度です。取得できないときは null です。</summary>
        public ColorDpi? Dpi { get; init; }

        // 原画のサンプルが持つアルファとの関係は、展開した RGBA の格納形式と異なる場合がある。
        public AlphaMode OriginalAlpha { get; init; } = SampleAlpha;
    }

    /// <summary>同じ復号で得た値を借ります。各画素は正規化した ushort の RGBA または CMYK です。
    /// CMYK の第4成分は K です。アルファがある場合は別プレーンです。返却まで格納内容を変更できません。</summary>
    public interface IOriginalImageLease : IDisposable
    {
        OriginalImageDescription Description
        {
            get;
        }
        ReadOnlyMemory<ushort> Samples
        {
            get;
        }
        ReadOnlyMemory<ushort> SeparateAlpha
        {
            get;
        }
    }
    /// <summary>標準ファクトリーが選択した一回分の読取りです。</summary>
    public sealed record OriginalImageReadRequest(string FilePath, CancellationToken Cancellation)
    {
        internal ICpuResourceMemoryBudget? CpuMemory { get; init; }

        /// <summary>標本配列の所有権をこの要求に移し、ホストがそのまま保持できる原画を作ります。
        /// 成功後、発行側は配列を変更・再利用せず、返された原画をホストへ渡します。
        /// 渡せなかった場合は発行側が Dispose します。色と配置の検証は借用時と同じです。</summary>
        public IOriginalImageLease TransferOwnership(OriginalImageDescription description, ushort[] samples, ushort[]? separateAlpha = null)
        {
            ArgumentNullException.ThrowIfNull(description);
            ArgumentNullException.ThrowIfNull(samples);
            Cancellation.ThrowIfCancellationRequested();
            return ImageSourceBinding.OwnOriginal(this, description, samples, separateAlpha ?? []);
        }
    }
    /// <summary>画像の原画と色の出所を一度の取得で渡す任意の参加契約です。</summary>
    internal interface IOriginalImageSourceParticipant : IParticipant
    {
        int OriginalImageCapabilityRevision
        {
            get;
        }
        bool TryAcquireOriginalImage(OriginalImageReadRequest request, out IOriginalImageLease? image, out string reason);
    }
}
