using System.Globalization;
using System.Text;
using System.Text.Json;

namespace YMM4ColorManagementPlugin.ColorModel.Definitions
{
    /// <summary>定義のダイジェストがプロパティ順や数値の表記に依存しないように JSON を正規化します。</summary>
    internal static class CanonicalDefinitionJson
    {
        internal static void Write(JsonElement value, Utf8JsonWriter writer)
        {
            switch (value.ValueKind)
            {
                case JsonValueKind.Object:
                    var fields = value.EnumerateObject().ToArray();
                    if (fields.Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != fields.Length)
                    {
                        throw new InvalidDataException("color-definition-duplicate-property");
                    }

                    writer.WriteStartObject();
                    foreach (var p in fields.OrderBy(p => p.Name, StringComparer.Ordinal))
                    {
                        RequireTextSize(p.Name);
                        writer.WritePropertyName(p.Name);
                        Write(p.Value, writer);
                    }
                    writer.WriteEndObject();
                    break;
                case JsonValueKind.Array:
                    if (value.GetArrayLength() > 65536)
                    {
                        throw new InvalidDataException("color-definition-array-limit");
                    }

                    writer.WriteStartArray();
                    foreach (var element in value.EnumerateArray())
                    {
                        Write(element, writer);
                    }

                    writer.WriteEndArray();
                    break;
                case JsonValueKind.Number:
                    if (!value.TryGetDouble(out var number) || !double.IsFinite(number))
                    {
                        throw new InvalidDataException("color-definition-nonfinite-number");
                    }
                    // 元の表記が非ゼロなら、double への変換でゼロに丸められた入力として拒否する。
                    if (number == 0)
                    {
                        var source = value.GetRawText();
                        var exponent = source.IndexOfAny(['e', 'E']);
                        var significand = exponent < 0 ? source.AsSpan() : source.AsSpan(0, exponent);
                        if (significand.ContainsAny("123456789".AsSpan()))
                        {
                            throw new InvalidDataException("color-definition-number-underflow");
                        }
                    }
                    writer.WriteRawValue(number == 0 ? "0" : number.ToString("R", CultureInfo.InvariantCulture));
                    break;
                case JsonValueKind.String:
                    RequireTextSize(value.GetString()!);
                    writer.WriteStringValue(value.GetString());
                    break;
                case JsonValueKind.True:
                    writer.WriteBooleanValue(true);
                    break;
                case JsonValueKind.False:
                    writer.WriteBooleanValue(false);
                    break;
                case JsonValueKind.Null:
                    writer.WriteNullValue();
                    break;
                default:
                    throw new InvalidDataException("color-definition-json-kind");
            }
        }
        private static void RequireTextSize(string text)
        {
            if (Encoding.UTF8.GetByteCount(text) > 65536)
            {
                throw new InvalidDataException("color-definition-string-limit");
            }
        }
    }
}
