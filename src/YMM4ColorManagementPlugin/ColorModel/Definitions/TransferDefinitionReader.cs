using System.Collections.ObjectModel;
using System.Text.Json;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.ColorModel.Definitions
{
    internal static class TransferDefinitionReader
    {
        /// <summary>伝達関数の線形値の単位とパラメーターを検証し、復号・符号化の式は文字列として保持します。</summary>
        internal static TransferDefinition Read(ColorDefinitionDocument source, JsonElement root)
        {
            DefinitionSchema.RootFields(root, "expressionLanguage", "mathSemanticsVersion", "linearUnit", "sceneUnitNits",
                "decode", "encode", "parameters", "domain", "extensionPolicy", "requiredVectorOperation", "decodeSamples", "sampleUnitNits");
            DefinitionSchema.Version(root, "mathSemanticsVersion");
            if (DefinitionSchema.Text(root, "expressionLanguage") != "scalar-expression-v1")
            {
                throw DefinitionSchema.Error("expression-language-unsupported");
            }

            var unit = DefinitionSchema.Text(root, "linearUnit") switch
            {
                "relative-white" => ColorLinearUnit.RelativeWhite,
                "absolute-nits" => ColorLinearUnit.AbsoluteNits,
                "scene-relative" => ColorLinearUnit.SceneRelative,
                _ => throw DefinitionSchema.Error("linear-unit-unsupported")
            };
            double? sceneUnit = null;
            if (unit == ColorLinearUnit.SceneRelative)
            {
                sceneUnit = DefinitionSchema.Number(root, "sceneUnitNits");
                if (sceneUnit <= 0)
                {
                    throw DefinitionSchema.Error("scene-unit-invalid");
                }
            }
            else if (root.TryGetProperty("sceneUnitNits", out _))
            {
                throw DefinitionSchema.Error("scene-unit-unexpected");
            }

            var requiredVector = root.TryGetProperty("requiredVectorOperation", out _) ? DefinitionSchema.Text(root, "requiredVectorOperation") : null;
            if (requiredVector is not null && requiredVector != "hlg-ootf")
            {
                throw DefinitionSchema.Error("required-vector-unsupported");
            }
            // HLG の OOTF には、正規化されたシーン値を渡す。ここではシーン相対で sceneUnitNits が 100 の定義を要求する。
            if (requiredVector is not null && (unit != ColorLinearUnit.SceneRelative || sceneUnit != 100))
            {
                throw DefinitionSchema.Error("hlg-normalized-scene-required");
            }

            var parameters = DefinitionSchema.Required(root, "parameters");
            if (parameters.ValueKind != JsonValueKind.Array || parameters.GetArrayLength() > 4096)
            {
                throw DefinitionSchema.Error("parameters-invalid");
            }

            var values = new Dictionary<string, ColorExpressionParameter>(StringComparer.Ordinal);
            foreach (var parameter in parameters.EnumerateArray())
            {
                DefinitionSchema.Fields(parameter, "id", "displayName", "default", "minimum", "maximum", "step");
                var id = DefinitionSchema.Text(parameter, "id");
                var value = new ColorExpressionParameter(id, DefinitionSchema.Text(parameter, "displayName"),
                    DefinitionSchema.Number(parameter, "default"), DefinitionSchema.Number(parameter, "minimum"),
                    DefinitionSchema.Number(parameter, "maximum"), DefinitionSchema.Number(parameter, "step"));
                if (value.Minimum > value.Maximum || value.Default < value.Minimum || value.Default > value.Maximum || value.Step <= 0)
                {
                    throw DefinitionSchema.Error("parameter-range-invalid");
                }

                if (!values.TryAdd(id, value))
                {
                    throw DefinitionSchema.Error("parameter-duplicate");
                }
            }
            var extension = DefinitionSchema.Text(root, "extensionPolicy") switch
            {
                "expression-defined" => ScalarExtensionPolicy.ExpressionDefined,
                "reject" => ScalarExtensionPolicy.Reject,
                _ => throw DefinitionSchema.Error("extension-policy-unsupported")
            };
            var decode = DefinitionSchema.Text(root, "decode");
            var encode = root.TryGetProperty("encode", out _) ? DefinitionSchema.Text(root, "encode") : null;
            var domain = DefinitionSchema.Domain(root);
            TransferFunction? sampled = null;
            double? sampleUnit = root.TryGetProperty("sampleUnitNits", out _) ? DefinitionSchema.Number(root, "sampleUnitNits") : null;
            if (root.TryGetProperty("decodeSamples", out var data))
            {
                if (data.ValueKind != JsonValueKind.Array || data.GetArrayLength() < 2 || values.Count != 0 || requiredVector is not null ||
                    decode != "x" || encode != "x" || extension != ScalarExtensionPolicy.ExpressionDefined ||
                    unit == ColorLinearUnit.SceneRelative || (unit == ColorLinearUnit.AbsoluteNits) != sampleUnit.HasValue || sampleUnit is <= 0)
                {
                    throw DefinitionSchema.Error("sampled-transfer-invalid");
                }

                sampled = TransferFunction.FromDecodeSamples(data.EnumerateArray().Select(point =>
                {
                    DefinitionSchema.Fields(point, "encoded", "linear");
                    return new TransferSample(DefinitionSchema.Number(point, "encoded"), DefinitionSchema.Number(point, "linear"));
                }));
                if (sampled.DecodeSamples[0].Encoded != domain.Minimum || sampled.DecodeSamples[^1].Encoded != domain.Maximum)
                {
                    throw DefinitionSchema.Error("sampled-transfer-domain-mismatch");
                }
            }
            else if (sampleUnit is not null)
            {
                throw DefinitionSchema.Error("sampled-transfer-unit-unexpected");
            }

            return new(source, unit, sceneUnit, decode, encode,
                new ReadOnlyDictionary<string, ColorExpressionParameter>(values), domain, extension, requiredVector)
            {
                SampledTransfer = sampled,
                SampleUnitNits = sampleUnit
            };
        }
    }
}
