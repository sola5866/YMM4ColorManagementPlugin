using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using YukkuriMovieMaker.Commons;

namespace YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Settings.Serialization
{
    internal static class CstSettingsSerialization
    {
        private const int Version = 1;

        internal static JObject Capture(ColorSpaceTransformVideoEffect effect)
        {
            var value = CstSettingsDocument.Capture(effect);
            try
            {
                value.Validate();
            }
            catch (Exception error) when (error is System.IO.InvalidDataException or ArgumentException)
            {
                Log.Default.Write("Color Management: CST settings cannot be saved; saving initial settings.", error);
                value = new CstSettingsDocument();
            }

            var json = JObject.FromObject(value, JsonSerializer.Create());
            json.Remove(nameof(CstSettingsDocument.UnresolvedMappingId));
            json.AddFirst(new JProperty("Version", Version));
            WriteMapping(json, "ToneMapping", ToneId(value.ToneMapping!.Method!), effect.UnresolvedToneSettings);
            WriteMapping(json, "GamutMapping", GamutId(value.GamutMapping!.Method!), effect.UnresolvedGamutSettings);
            return json;
        }

        internal static bool TryRestore(ColorSpaceTransformVideoEffect effect, JObject? document)
        {
            if (document?["Version"] is not JValue { Type: JTokenType.Integer } version || !version.Equals(new JValue(Version)))
            {
                return false;
            }

            JObject? unresolvedTone = null, unresolvedGamut = null;
            CstSettingsDocument candidate;
            try
            {
                var json = (JObject)document.DeepClone();
                json.Remove("Version");
                unresolvedTone = ReadMapping(json, "ToneMapping", id => id switch
                {
                    "None" or "Mobius" or "Ymm4Hlg" or "Ymm4Pq" => id,
                    "RgbClip" => "Clip",
                    _ => null,
                });
                unresolvedGamut = ReadMapping(json, "GamutMapping", id => id switch
                {
                    "None" or "LuminancePreservingSoftCompression" => id,
                    "RgbClip" => "Clip",
                    _ => null,
                });
                candidate = json.ToObject<CstSettingsDocument>(JsonSerializer.Create()) ??
                    throw new JsonSerializationException("cst-settings-null");
                candidate.UnresolvedMappingId = null;
                candidate.Validate();
            }
            catch (Exception error) when (error is System.IO.InvalidDataException or ArgumentException)
            {
                Log.Default.Write("Color Management: CST settings are invalid; using initial settings.", error);
                candidate = new CstSettingsDocument();
            }
            candidate.Apply(effect);
            effect.SetUnresolvedMappings(unresolvedTone, unresolvedGamut);
            return true;
        }

        private static void WriteMapping(JObject document, string key, string id, JObject? unresolved)
        {
            if (unresolved is not null)
            {
                document[key] = unresolved.DeepClone();
                return;
            }
            var mapping = (JObject)document[key]!;
            mapping.Remove("Method");
            mapping.AddFirst(new JProperty("MethodId", id));
        }

        private static JObject? ReadMapping(JObject document, string key, Func<string, string?> getMethod)
        {
            if (document.Property(key) is null)
            {
                return null;
            }
            if (document[key] is not JObject mapping || mapping["MethodId"] is not JValue { Type: JTokenType.String } identity ||
                string.IsNullOrWhiteSpace(identity.Value<string>()))
            {
                throw new System.IO.InvalidDataException($"cst-settings-{key}-id");
            }
            var method = getMethod(identity.Value<string>()!);
            if (method is null)
            {
                document[key] = new JObject { ["Method"] = "None" };
                return mapping;
            }
            mapping.Remove("MethodId");
            mapping["Method"] = method;
            return null;
        }

        private static string ToneId(string method) => method switch
        {
            "Clip" => "RgbClip",
            "None" or "Mobius" or "Ymm4Hlg" or "Ymm4Pq" => method,
            _ => throw new InvalidOperationException("cst-tone-id"),
        };

        private static string GamutId(string method) => method switch
        {
            "Clip" => "RgbClip",
            "None" or "LuminancePreservingSoftCompression" => method,
            _ => throw new InvalidOperationException("cst-gamut-id"),
        };
    }
}
