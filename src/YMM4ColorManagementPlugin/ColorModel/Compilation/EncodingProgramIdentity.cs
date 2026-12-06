using YMM4ColorManagementPlugin.PluginApi.Color;
using System.Security.Cryptography;
using System.Text.Json;
using YMM4ColorManagementPlugin.ColorModel.Definitions;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.ColorModel.Compilation
{
    internal static class EncodingProgramIdentity
    {
        /// <summary>コンパイラーの意味論の版、定義の参照、数値パラメーターから計画の SHA-256 を作ります。</summary>
        internal static string Create(EncodingReference reference, EncodingParameters parameters)
        {
            var source = JsonSerializer.Serialize(new
            {
                compilerSemantics = "encoding-program-v1",
                reference.Scope,
                reference.Id,
                reference.Digest,
                parameters.SdrWhiteNits,
                parameters.SceneUnitNits,
                parameters.HlgPeakNits,
                parameters.HlgSystemGamma,
                transferParameters = parameters.TransferParameters
            });
            using var document = JsonDocument.Parse(source);
            using var bytes = new MemoryStream();
            // 可変個数の伝達関数パラメーターも、キーの並びに左右されない形でハッシュ化する。
            using (var writer = new Utf8JsonWriter(bytes))
            {
                CanonicalDefinitionJson.Write(document.RootElement, writer);
            }

            return Convert.ToHexStringLower(SHA256.HashData(bytes.ToArray()));
        }
    }
}
