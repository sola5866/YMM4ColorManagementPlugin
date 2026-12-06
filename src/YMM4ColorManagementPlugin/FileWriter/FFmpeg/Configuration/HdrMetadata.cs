using System.Globalization;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Configuration
{
    internal sealed record Chromaticity(double X, double Y)
    {
        internal void Validate()
        {
            if (!double.IsFinite(X) || !double.IsFinite(Y) || X < 0 || Y <= 0 || X > 1 || Y > 1 || X + Y > 1.0000000001)
            {
                throw new FormatException("Invalid xy chromaticity.");
            }
        }
        internal string Encode()
        {
            Validate();
            return FormattableString.Invariant($"{Math.Round(X * 50000, MidpointRounding.AwayFromZero):0},{Math.Round(Y * 50000, MidpointRounding.AwayFromZero):0}");
        }
    }

    /// <summary>明示的に指定されたマスタリング情報です。出力の目標輝度やコンテンツ輝度とは独立しています。</summary>
    internal sealed record MasteringDisplay(Chromaticity Red, Chromaticity Green, Chromaticity Blue,
        Chromaticity White, double MinimumNits, double MaximumNits)
    {
        internal string Encode()
        {
            ArgumentNullException.ThrowIfNull(Red);
            ArgumentNullException.ThrowIfNull(Green);
            ArgumentNullException.ThrowIfNull(Blue);
            ArgumentNullException.ThrowIfNull(White);
            Red.Validate();
            Green.Validate();
            Blue.Validate();
            White.Validate();
            if (!double.IsFinite(MinimumNits) || !double.IsFinite(MaximumNits)
                || MinimumNits < 0 || MaximumNits <= MinimumNits || MaximumNits > 10000)
            {
                throw new FormatException("Invalid mastering luminance range.");
            }

            var min = Math.Round(MinimumNits * 10000, MidpointRounding.AwayFromZero);
            var max = Math.Round(MaximumNits * 10000, MidpointRounding.AwayFromZero);
            if (min >= max)
            {
                throw new FormatException("Mastering luminance range collapses after quantization.");
            }

            return FormattableString.Invariant($"G({Green.Encode()})B({Blue.Encode()})R({Red.Encode()})WP({White.Encode()})L({max:0},{min:0})");
        }
    }

    internal sealed record HdrMetadata(MasteringDisplay? Mastering = null, int? MaxCll = null, int? MaxFall = null)
    {
        internal bool IsSet => Mastering is not null || MaxCll is not null || MaxFall is not null;

        internal void Validate(bool pq)
        {
            if (IsSet && !pq)
            {
                throw new FormatException("Static HDR metadata is supported only by the PQ preset.");
            }

            _ = Mastering?.Encode();
            // 未指定の値を 0 で補わず、MaxCLL と MaxFALL は両方指定するか、両方省略する。
            if (MaxCll.HasValue != MaxFall.HasValue)
            {
                throw new FormatException("Specify both MaxCLL and MaxFALL, or leave both unset.");
            }

            if (MaxCll is < 1 or > 65535 || MaxFall is < 1 or > 65535 || MaxFall > MaxCll)
            {
                throw new FormatException("Content light levels must be positive 16-bit integers and MaxFALL must not exceed MaxCLL.");
            }
        }

        internal string EncodeX265(bool pq)
        {
            Validate(pq);
            var values = new List<string>();
            if (Mastering is not null)
            {
                values.Add("master-display=" + Mastering.Encode());
            }

            if (MaxCll is not null)
            {
                values.Add(FormattableString.Invariant($"max-cll={MaxCll},{MaxFall}"));
            }
            // x265 は既定で値が 0 の CLL メッセージを出す場合があるため、未指定なら明示的に省く。
            values.Add(MaxCll is null ? "cll=0" : "cll=1");
            values.Add(IsSet ? "hdr10=1" : "hdr10=0");
            return string.Join(':', values);
        }
    }
}
