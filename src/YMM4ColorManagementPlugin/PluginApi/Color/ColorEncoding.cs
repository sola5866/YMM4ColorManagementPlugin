using System.Security.Cryptography;
using System.Text;

namespace YMM4ColorManagementPlugin.PluginApi.Color
{
    /// <summary>
    /// 共有 RGB 画素の解釈を表す変更不可の値です。素材の来歴や GPU 資源から独立しています。
    /// Canonical は線形 BT.2020／D65・100 nit の固定契約です。それ以外の状態は、
    /// 明示された定義と解決済みのパラメーターを保持します。
    /// </summary>
    internal sealed class ColorEncoding : IEquatable<ColorEncoding>
    {
        public static ColorEncoding Canonical { get; } = new();
        public const string MathSemanticsVersion = "math1";
        private string? semanticIdentity;
        private ColorEncoding() => Parameters = new EncodingParameters();

        public ColorEncoding(EncodingReference definition, EncodingParameters parameters)
        {
            ArgumentNullException.ThrowIfNull(definition);
            ArgumentNullException.ThrowIfNull(parameters);
            Definition = definition;
            Parameters = parameters;
        }

        private string ComputeLegacyIdentity()
        {
            if (Definition is not { } definition)
            {
                return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
                    "shared-color-encoding-v1/" + MathSemanticsVersion + "/" + "canonical-linear-bt2020-v1")));
            }

            var parameters = Parameters;
            using var bytes = new MemoryStream();
            using (var writer = new BinaryWriter(bytes, Encoding.UTF8, leaveOpen: true))
            {
                writer.Write("shared-color-encoding-v1");
                writer.Write(MathSemanticsVersion);
                writer.Write((int)definition.Scope);
                writer.Write(definition.Id);
                writer.Write(definition.Digest);
                writer.Write(parameters.SdrWhiteNits);
                foreach (var value in new[] { parameters.SceneUnitNits, parameters.HlgPeakNits, parameters.HlgSystemGamma })
                {
                    writer.Write(value.HasValue);
                    if (value.HasValue)
                    {
                        writer.Write(value.Value);
                    }
                }
                writer.Write(parameters.TransferParameters.Count);
                foreach (var pair in parameters.TransferParameters.OrderBy(pair => pair.Key, StringComparer.Ordinal))
                {
                    writer.Write(pair.Key);
                    writer.Write(pair.Value);
                }
            }
            return Convert.ToHexStringLower(SHA256.HashData(bytes.ToArray()));
        }
        public bool IsCanonical => Definition is null;
        public EncodingReference? Definition
        {
            get;
        }
        public EncodingParameters Parameters
        {
            get;
        }
        /// <summary>SDK 6 の照合用です。画素を処理する経路では解決済みの色か型付きの値を使います。</summary>
        public string SemanticIdentity => Volatile.Read(ref semanticIdentity) ?? LazyInitializer.EnsureInitialized(ref semanticIdentity, ComputeLegacyIdentity);
        public static ColorEncoding FromProgram(ColorEncodingPlan program)
        {
            ArgumentNullException.ThrowIfNull(program);
            return new(program.Encoding, program.Parameters);
        }
        public bool Equals(ColorEncoding? other) => ReferenceEquals(this, other) ||
            other is not null && Definition == other.Definition && Parameters.MatchExactly(other.Parameters);
        public override bool Equals(object? other) => other is ColorEncoding encoding && Equals(encoding);
        public override int GetHashCode() => HashCode.Combine(Definition, Parameters.GetExactHashCode());
    }
}
