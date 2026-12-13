// 復号した色タグと、その観測元を定義する。

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Contracts
{
    internal enum DecodedColorPrimaries
    {
        Unsupported = -1,
        Unknown = 0,
        Bt709 = 1,
        Bt2020 = 2,
        Smpte170M = 3,
        Bt470Bg = 4,
    }

    internal enum DecodedColorTransfer
    {
        Unsupported = -1,
        Unknown = 0,
        Bt709 = 1,
        Pq = 2,
        Hlg = 3,
        Smpte170M = 4,
        Srgb = 5,
    }

    internal enum DecodedColorMatrix
    {
        Unsupported = -1,
        Unknown = 0,
        Bt709Ncl = 1,
        Bt2020Ncl = 2,
        IdentityRgb = 3,
        Bt601 = 4,
    }

    internal enum DecodedColorRange
    {
        Unsupported = -1,
        Unknown = 0,
        Limited = 1,
        Full = 2,
    }

    internal sealed record DecodedColorSignal(
        DecodedColorPrimaries Primaries,
        DecodedColorTransfer Transfer,
        DecodedColorMatrix Matrix,
        DecodedColorRange Range)
    {
        internal static DecodedColorSignal Unknown
        {
            get;
        } = new(
            DecodedColorPrimaries.Unknown,
            DecodedColorTransfer.Unknown,
            DecodedColorMatrix.Unknown,
            DecodedColorRange.Unknown);
    }

    /// <summary>
    /// フレーム、コーデック、コンテナーから得た色タグを観測元ごとに保持する。
    /// </summary>
    /// <param name="Frame">復号フレームの色タグ。</param>
    /// <param name="Codec">復号器の色タグ。</param>
    /// <param name="Container">コンテナーの色タグ。</param>
    /// <param name="IsOpaque">格納形式から不透明と確定できた場合に true。</param>
    internal sealed record DecodedSourceColorEvidence(
        DecodedColorSignal Frame,
        DecodedColorSignal Codec,
        DecodedColorSignal Container,
        bool IsOpaque)
    {
        internal double? DeclaredMaxCllNits
        {
            get; init;
        }
    }
}
