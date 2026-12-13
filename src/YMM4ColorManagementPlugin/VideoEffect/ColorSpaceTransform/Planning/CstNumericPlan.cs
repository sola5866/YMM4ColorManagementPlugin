// 標準経路の入出力色とトーン・色域処理を決め、GPU に渡す定数をシェーダーのバッファー配置に合わせて詰める。
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Settings.Color;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Processing;
using System.IO;
using System.Numerics;
using YukkuriMovieMaker.Player.Video;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Settings.Serialization;
namespace YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Planning
{
    internal sealed record CstAxisPlan(string Gamut, string Transfer, int TransferIndex, double Gamma, double White, double Unit,
        double HlgPeak, double HlgGamma, double? NominalPeak, CstCoefficients.Gamut Coefficients)
    {
        internal float Scale => (float)(CstColorDefinitions.Transfer(Transfer)?.Role switch
        {
            CstTransferRole.Pq => .01,
            CstTransferRole.Linear or CstTransferRole.Scene => Unit / 100,
            _ => White / 100,
        });
    }
    internal sealed record CstNumericPlan(CstAxisPlan Input, CstAxisPlan Output, MobiusToneMappingPlan? Tone, GamutMappingPlan? Gamut, CstToneLutPlan? Lut = null)
    {
        internal static CstAxisPlan StandardSrgb { get; } = Axis(new CstSettingsDocument(), input: true);
        internal bool IsIdentity => Tone is null && Gamut is null && Lut is null && Input.Gamut == Output.Gamut && Input.Transfer == Output.Transfer && Input.Scale == Output.Scale
            && (Input.Transfer != "gamma" || Input.Gamma == Output.Gamma) && (Input.Transfer != "hlg" || Input.HlgPeak == Output.HlgPeak && Input.HlgGamma == Output.HlgGamma);
        internal static CstAxisPlan Axis(CstSettingsDocument settings, bool input)
        {
            var i = settings.Input ?? throw new ArgumentException("cst-input-settings");
            var o = settings.Output ?? throw new ArgumentException("cst-output-settings");
            var axis = input ? (CstSettingsDocument.AxisDocument)i : o;
            var automatic = input ? i.Mode == "Automatic" : o.Target == "TimelineColorSpace";
            var gamut = automatic ? "bt709-d65" : axis.GamutId!;
            var transfer = automatic ? "srgb" : axis.TransferId!;
            var coefficients = CstCoefficients.Shared.Value;
            if (!coefficients.Gamuts.TryGetValue(gamut, out var matrix) || !CstColorDefinitions.IsAllowed(gamut, transfer, input))
            {
                throw new NotSupportedException("cst-encoding-unsupported:" + gamut + "/" + transfer);
            }

            var index = Array.IndexOf(coefficients.Transfers, transfer);
            if (index < 0)
            {
                throw new NotSupportedException("cst-transfer-unsupported");
            }

            var white = automatic || axis.ReferenceWhiteMode == "Automatic" ? 100 : axis.ReferenceWhiteNits!.Value;
            var unit = automatic ? 100 : axis.LinearUnitNits!.Value;
            var peak = automatic ? 1000 : axis.HlgPeakNits!.Value;
            var hlg = automatic ? 1.2 : axis.HlgSystemGammaMode == "Automatic" ? HlgDisplayParameters.SystemGammaFromPeak(peak) : axis.HlgSystemGamma!.Value;
            var gamma = automatic ? 2.4 : axis.Gamma!.Value;
            double? nominal = white;
            if (coefficients.Scenes.TryGetValue(transfer, out var scene))
            {
                white = i.SceneWhiteMode == "Automatic" ? 100 : i.SceneWhiteNits!.Value;
                unit = white / scene.White;
                nominal = scene.Peak * unit;
            }
            else if (transfer == "hlg")
            {
                nominal = peak;
            }
            else if (transfer == "linear")
            {
                nominal = unit;
            }
            else if (transfer == "pq")
            {
                nominal = input ? (i.PqPeakSource == "Manual" ? i.PqPeakNits : 1000) : (o.PqPeakSource == "Manual" ? o.PqPeakNits : null);
            }

            if (!double.IsFinite(white) || white <= 0 || !double.IsFinite(unit) || unit <= 0 || !double.IsFinite(gamma) || gamma < 1 || gamma > 4 || !double.IsFinite(peak) || peak <= 0 || !double.IsFinite(hlg) || hlg <= 0
                || nominal is { } n && (!double.IsFinite(n) || n < 0))
            {
                throw new ArgumentException("cst-numerical-parameters");
            }

            return new(gamut, transfer, index, gamma, white, unit, peak, hlg, nominal, matrix);
        }
        internal static CstNumericPlan Resolve(ColorSpaceTransformVideoEffect effect, TimelineSourceUsage usage, out long revision, out string? error,
            bool useFixedStandardColor = false)
        {
            var snapshot = effect.CaptureExecutionState();
            var settings = snapshot.Settings;
            revision = snapshot.Tone.Revision;
            if (settings.UnresolvedMappingId is { } id)
            {
                throw new NotSupportedException("cst-unresolved-mapping:" + id);
            }
            var input = useFixedStandardColor ? StandardSrgb : Axis(settings, true);
            var output = useFixedStandardColor ? StandardSrgb : Axis(settings, false);
            error = null;
            MobiusToneMappingPlan? tone = null;
            var method = settings.ToneMapping ?? throw new ArgumentException("cst-tone-settings");
            var mobius = method.Mobius!;
            var clip = method.RgbClip!;
            var lut = CstToneLutPlan.Resolve(method.Method!, 100);
            if (method.Method == "Clip")
            {
                var limit = clip.Automatic == true ? output.NominalPeak : clip.LuminanceNits;
                if (limit is { } peak)
                {
                    MobiusToneMappingPlan.TryCreateRgbClip(peak, out tone, out error);
                }
                else
                {
                    error = "cst-auto-peak-unavailable";
                }
            }
            else if (method.Method == "Mobius")
            {
                if (mobius.Automatic != true)
                {
                    MobiusToneMappingPlan.TryCreate(mobius.InputPeakNits!.Value, mobius.OutputPeakNits!.Value,
                        mobius.KneeNits!.Value, mobius.ExposureScale!.Value, mobius.ChannelMixPercent!.Value / 100, out tone, out error);
                }
                else if (output.NominalPeak == 0)
                {
                    MobiusToneMappingPlan.TryCreateRgbClip(0, out tone, out error);
                }
                else if (input.NominalPeak is { } source && output.NominalPeak is { } target)
                {
                    MobiusToneMappingPlan.TryCreate(source, target, target * .5, 1, 0, out tone, out error);
                }
                else
                {
                    error = "cst-auto-peak-unavailable";
                }
            }
            else if (method.Method != "None" && lut is null)
            {
                throw new NotSupportedException("cst-mapping-not-yet-supported");
            }

            if (error is not null)
            {
                var accepted = snapshot.Tone;
                if (error == "cst-auto-peak-unavailable")
                {
                    if (usage == TimelineSourceUsage.Exporting)
                    {
                        throw new NotSupportedException("cst-configuration-failure:" + error);
                    }
                }
                else if (usage == TimelineSourceUsage.Exporting || accepted.InvalidSaved || !accepted.HasAccepted || accepted.Project is not null)
                {
                    throw new NotSupportedException("cst-configuration-failure:" + error);
                }
                else
                {
                    tone = CstToneState.Decode(accepted.Tone);
                }
            }
            tone?.ValidateMatrices(output.Coefficients.FromCanonical, output.Coefficients.ToCanonical);
            var mapping = settings.GamutMapping ?? throw new ArgumentException("cst-gamut-settings");
            var mode = mapping.Method switch
            {
                "None" => 0,
                "Clip" => 1,
                "LuminancePreservingSoftCompression" => 2,
                _ => throw new NotSupportedException("cst-gamut-unsupported")
            };
            var gamut = mode == 0 ? null : GamutMappingPlan.Create(mode, mapping.CompressionStartPercent!.Value, tone is { Compress: true } ? tone.Output : 0, output.Coefficients.FromCanonical, output.Coefficients.ToCanonical);
            return new(input, output, tone, gamut, lut);
        }
        internal float[] Constants()
        {
            var values = new float[140];
            void Rows(int start, float[] matrix)
            {
                for (int r = 0; r < 3; r++)
                {
                    for (int c = 0; c < 3; c++)
                    {
                        values[start + r * 4 + c] = matrix[r * 3 + c];
                    }
                }
            }
            Rows(0, Input.Coefficients.ToCanonical);
            Rows(12, Input.Coefficients.FromCanonical);
            Rows(24, Output.Coefficients.FromCanonical);
            Rows(36, Output.Coefficients.ToCanonical);
            void AxisValues(int offset, CstAxisPlan a)
            {
                values[offset] = a.Scale;
                values[offset + 1] = (float)a.Gamma;
                values[offset + 2] = (float)a.HlgPeak;
                values[offset + 3] = (float)a.HlgGamma;
            }
            AxisValues(48, Input);
            AxisValues(52, Output);
            void WriteHlgWeights(CstAxisPlan axis, int offset)
            {
                if (axis.Transfer == "hlg")
                {
                    Array.Copy(axis.Coefficients.HlgLuma ?? throw new InvalidDataException("cst-hlg-weights-unavailable"), 0, values, offset, 3);
                }
            }
            WriteHlgWeights(Input, 56);
            WriteHlgWeights(Output, 60);
            values[64] = Input.TransferIndex;
            values[65] = Output.TransferIndex;
            values[66] = Tone is null ? 0 : 1;
            values[67] = Gamut?.Mode ?? 0;
            if (Tone is { } t)
            {
                values[68] = t.Peak;
                values[69] = t.Output;
                values[70] = t.Knee;
                values[71] = t.Scale;
                values[72] = t.Coefficient;
                values[73] = t.ChannelMix;
                values[74] = t.Mode;
            }
            else
            {
                values[71] = 1;
            }

            static bool Identity(float[] m) => Enumerable.Range(0, 9).All(i => m[i] == (i % 4 == 0 ? 1 : 0));
            values[75] = (Identity(Output.Coefficients.FromCanonical) ? 1 : 0) | (Identity(Output.Coefficients.ToCanonical) ? 2 : 0);
            if (Gamut is { } g)
            {
                values[128] = g.Start;
                values[129] = g.Peak;
                values[132] = g.Weights.X;
                values[133] = g.Weights.Y;
                values[134] = g.Weights.Z;
            }
            if (Lut is { } lut)
            {
                values[136] = lut.Peak;
                values[137] = lut.White;
            }
            if (values.Any(v => !float.IsFinite(v)) || Input.Scale <= 0 || Output.Scale <= 0)
            {
                throw new NotSupportedException("cst-constants-outside-float32");
            }

            return values;
        }
    }
}
