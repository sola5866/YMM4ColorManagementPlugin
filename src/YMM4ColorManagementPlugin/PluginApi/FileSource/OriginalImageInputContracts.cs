using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.Color;
namespace YMM4ColorManagementPlugin.PluginApi.FileSource
{
    // 原画だけを辞退し、標準 WIC が返す完成ビットマップを使えることをホストに伝える。
    internal sealed class OriginalImageRequiresStandardWicException(string reason, Exception? inner = null)
        : Exception(reason, inner);

    internal enum OriginalImageColorKind
    {
        EmbeddedIcc = 1, AssumedSrgb = 2
    }

    // 配置や SDR 白輝度の適用前に確定した入力情報。このオプションの CPU 経路は
    // CMM の計画や GPU の使用権限を渡さない。
    internal sealed class OriginalImageSourceColor
    {
        public const int ResolutionVersion = 1;
        private readonly byte[] icc;
        public OriginalImageColorKind Kind
        {
            get;
        }
        public ColorEncoding? SrgbEncoding
        {
            get;
        }
        public int IccByteLength => icc.Length;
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
        public OriginalImageSourceColor(ColorEncoding srgb)
        {
            SrgbEncoding = srgb ?? throw new ArgumentNullException(nameof(srgb));
            icc = [];
            Kind = OriginalImageColorKind.AssumedSrgb;
        }
        public byte[] CopyIccBytes() => (byte[])icc.Clone();
    }

    internal sealed record OriginalImageDescription(int Width, int Height, ImageDeviceColorModel Model,
        int SampleDepth, int OriginalIndexDepth, bool OriginalGray, AlphaMode SampleAlpha,
        Guid AcquisitionId, OriginalImageSourceColor SourceColor)
    {
        // 原画のサンプルが持つアルファとの関係は、展開した RGBA の格納形式と異なる場合がある。
        public AlphaMode OriginalAlpha { get; init; } = SampleAlpha;
    }

    /// <summary>同じ復号で得た値を借ります。各画素は正規化した ushort の RGBA または CMYK です。
    /// CMYK の第4成分は K です。アルファがある場合は別プレーンです。返却まで格納内容を変更できません。</summary>
    internal interface IOriginalImageLease : IDisposable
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
    internal sealed record OriginalImageReadRequest(string FilePath, CancellationToken Cancellation)
    {
        internal ICpuResourceMemoryBudget? CpuMemory
        {
            get; init;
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
    internal interface ITrustedOriginalImageLease : IOriginalImageLease
    {
        Func<string, (string Route, object? Execute, string? Reason)>? SelectRenderRoute => null;
    }
}
