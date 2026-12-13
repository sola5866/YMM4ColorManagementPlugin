// ビルド時に生成した伝達関数の順序、原色変換行列、シーン係数を埋込み資源から一度だけ読む。
using System.IO;
using YMM4ColorManagementPlugin.PluginApi;
using System.Text.Json;
namespace YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Processing
{
    internal sealed class CstCoefficients
    {
        internal sealed record Gamut(string Id, RgbGamut Space, float[] ToCanonical, float[] FromCanonical, float[]? HlgLuma);
        internal sealed record Scene(string Id, double White, double Peak);
        internal static readonly Lazy<CstCoefficients> Shared = new(Read);
        internal string[] Transfers { get; private init; } = [];
        internal IReadOnlyDictionary<string, Gamut> Gamuts { get; private init; } = null!;
        internal IReadOnlyDictionary<string, Scene> Scenes { get; private init; } = null!;
        private static RgbGamut ReadGamut(JsonElement primaries)
        {
            Chromaticity Axis(string name)
            {
                var value = primaries.GetProperty(name);
                return new(value.GetProperty("X").GetDouble(), value.GetProperty("Y").GetDouble());
            }
            return new(new(Axis("Red"), Axis("Green"), Axis("Blue")), new(Axis("White")));
        }

        private static CstCoefficients Read()
        {
            using var stream = typeof(CstCoefficients).Assembly.GetManifestResourceStream("YMM4ColorManagementPlugin.Cst.Coefficients") ?? throw new InvalidOperationException("CST coefficients missing");
            using var json = JsonDocument.Parse(stream);
            var r = json.RootElement;
            if (r.GetProperty("schema").GetString() != "cst-uniform-v1")
            {
                throw new InvalidDataException("CST coefficient schema");
            }

            var gamuts = r.GetProperty("gamuts").EnumerateArray().Select(v => new Gamut(v.GetProperty("id").GetString()!, ReadGamut(v.GetProperty("primaries")), v.GetProperty("toCanonical").Deserialize<float[]>()!, v.GetProperty("fromCanonical").Deserialize<float[]>()!, v.GetProperty("luma").Deserialize<float[]>()!)).ToDictionary(v => v.Id, StringComparer.Ordinal);
            var scenes = r.GetProperty("scenes").EnumerateArray().Select(v => new Scene(v.GetProperty("id").GetString()!, v.GetProperty("white").GetDouble(), v.GetProperty("peak").GetDouble())).ToDictionary(v => v.Id, StringComparer.Ordinal);
            if (gamuts.Values.Any(g => g.ToCanonical.Length != 9 || g.FromCanonical.Length != 9
                || g.ToCanonical.Concat(g.FromCanonical).Any(x => !float.IsFinite(x))
                || g.HlgLuma is { } weights && (weights.Length != 3 || weights.Any(x => !float.IsFinite(x) || x <= 0))))
            {
                throw new InvalidDataException("CST coefficient shape");
            }

            return new()
            {
                Transfers = r.GetProperty("transfers").Deserialize<string[]>()!,
                Gamuts = gamuts,
                Scenes = scenes
            };
        }
    }
}
