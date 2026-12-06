using System.Text.Json;

namespace YMM4ColorManagementPlugin.ColorModel.Definitions
{
    internal static class CurveTableDefinitionReader
    {
        /// <summary>有限な RGB 三成分のサンプルを読み、逆変換を宣言した場合は各成分の狭義単調増加を検証します。</summary>
        internal static CurveTableDefinition Read(ColorDefinitionDocument source, JsonElement root)
        {
            DefinitionSchema.RootFields(root, "domain", "extensionPolicy", "channels", "inverse");
            if (DefinitionSchema.Text(root, "extensionPolicy") != "reject")
            {
                throw DefinitionSchema.Error("table-extension-unsupported");
            }

            var channels = DefinitionSchema.Required(root, "channels");
            if (channels.ValueKind != JsonValueKind.Array || channels.GetArrayLength() != 3)
            {
                throw DefinitionSchema.Error("table-channels-invalid");
            }

            var values = new List<double[]>();
            foreach (var channel in channels.EnumerateArray())
            {
                if (channel.ValueKind != JsonValueKind.Array || channel.GetArrayLength() is < 2 or > 65536)
                {
                    throw DefinitionSchema.Error("table-size-invalid");
                }

                var points = channel.EnumerateArray().Select(element =>
                {
                    if (element.ValueKind != JsonValueKind.Number || !element.TryGetDouble(out var number) || !double.IsFinite(number))
                    {
                        throw DefinitionSchema.Error("table-point-invalid");
                    }

                    return number;
                }).ToArray();
                values.Add(points);
            }
            // 倍精度のまま検証する。FP32 に丸めた後の隣接点は数値計画の作成時に再検証する。
            var inverse = DefinitionSchema.Boolean(root, "inverse");
            if (inverse && values.Any(channel => channel.Zip(channel.Skip(1), (left, right) => left < right).Any(increasing => !increasing)))
            {
                throw DefinitionSchema.Error("table-inverse-not-strictly-increasing");
            }

            return new(source, DefinitionSchema.Domain(root), values.ToArray(), inverse);
        }
    }
}
