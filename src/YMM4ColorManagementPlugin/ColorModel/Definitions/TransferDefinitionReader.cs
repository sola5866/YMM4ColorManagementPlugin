using System.Collections.ObjectModel;
using System.Text.Json;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.ColorModel.Definitions
{
    internal static class TransferDefinitionReader
    {
        /// <summary>組み込みの演算・係数と、公開 API が渡す曲線の節点を検証します。</summary>
        internal static TransferDefinition Read(ColorDefinitionDocument source, JsonElement root)
        {
            DefinitionSchema.RootFields(root, "function", "mathSemanticsVersion", "linearUnit", "sceneUnitNits",
                "hasInverse", "fixedGamma", "parameters", "domain", "extensionPolicy", "requiredVectorOperation", "decodeSamples", "linearUnitNits");
            DefinitionSchema.Version(root, "mathSemanticsVersion");
            var kind = DefinitionSchema.Text(root, "function") switch
            {
                "linear" => TransferFunctionKind.Linear,
                "srgb" => TransferFunctionKind.Srgb,
                "bt709" => TransferFunctionKind.Bt709,
                "bt709-scene" => TransferFunctionKind.Bt709Scene,
                "pq" => TransferFunctionKind.Pq,
                "hlg" => TransferFunctionKind.Hlg,
                "hlg-scene" => TransferFunctionKind.HlgScene,
                "gamma" => TransferFunctionKind.Gamma,
                "sampled" => TransferFunctionKind.Sampled,
                "sony-s-log3" => TransferFunctionKind.SonySLog3,
                "fujifilm-f-log2" => TransferFunctionKind.FujifilmFLog2,
                "canon-log-3" => TransferFunctionKind.CanonLog3,
                "nikon-n-log" => TransferFunctionKind.NikonNLog,
                "apple-log" => TransferFunctionKind.AppleLog,
                "panasonic-v-log" => TransferFunctionKind.PanasonicVLog,
                _ => throw DefinitionSchema.Error("transfer-function-unsupported")
            };
            var hasInverse = DefinitionSchema.Boolean(root, "hasInverse");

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
            double? fixedGamma = root.TryGetProperty("fixedGamma", out _) ? DefinitionSchema.Number(root, "fixedGamma") : null;
            if (kind == TransferFunctionKind.Gamma)
            {
                if (fixedGamma.HasValue ? fixedGamma <= 0 || values.Count != 0 :
                    values.Count != 1 || !values.TryGetValue("gamma", out var parameter) || parameter.Minimum <= 0)
                {
                    throw DefinitionSchema.Error("gamma-parameter-invalid");
                }
            }
            else if (fixedGamma.HasValue || values.Count != 0)
            {
                throw DefinitionSchema.Error("parameters-unexpected");
            }

            var domain = DefinitionSchema.Domain(root);
            TransferFunction? sampled = null;
            double? linearUnit = root.TryGetProperty("linearUnitNits", out _) ? DefinitionSchema.Number(root, "linearUnitNits") : null;
            if (linearUnit.HasValue && (unit != ColorLinearUnit.AbsoluteNits || linearUnit <= 0 ||
                kind is TransferFunctionKind.Pq or TransferFunctionKind.Hlg))
            {
                throw DefinitionSchema.Error("linear-unit-invalid");
            }

            if (kind == TransferFunctionKind.Sampled)
            {
                var data = DefinitionSchema.Required(root, "decodeSamples");
                if (data.ValueKind != JsonValueKind.Array || data.GetArrayLength() < 2 || requiredVector is not null ||
                    !hasInverse || extension != ScalarExtensionPolicy.ExpressionDefined ||
                    unit == ColorLinearUnit.SceneRelative || (unit == ColorLinearUnit.AbsoluteNits) != linearUnit.HasValue)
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
            else if (root.TryGetProperty("decodeSamples", out _))
            {
                throw DefinitionSchema.Error("sampled-transfer-unexpected");
            }

            return new(source, unit, sceneUnit, kind, hasInverse,
                new ReadOnlyDictionary<string, ColorExpressionParameter>(values), domain, extension, requiredVector)
            {
                SampledTransfer = sampled,
                LinearUnitNits = linearUnit,
                FixedGamma = fixedGamma
            };
        }
    }
}
