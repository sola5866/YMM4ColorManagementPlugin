using System.Globalization;
using System.IO;

namespace YMM4ColorManagementPlugin.ToneLutPacker
{
    internal static class CstCubeLut
    {
        // LUT の一辺の点数に続けて、各 RGB 行をリトルエンディアンの RGBA16F で書く。
        internal static void Write(string input, string output)
        {
            using var packed = new MemoryStream();
            using var writer = new BinaryWriter(packed);
            int size = 0;
            int count = 0;
            int lineNumber = 0;
            var headers = new HashSet<string>(StringComparer.Ordinal);
            InvalidDataException Invalid(string reason) => new($"{input}({lineNumber}): {reason}");

            foreach (var line in File.ReadLines(input))
            {
                lineNumber++;
                var data = line.Split('#', 2)[0].Trim();
                var fields = data.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (fields.Length == 0)
                {
                    continue;
                }

                switch (fields[0])
                {
                    case "TITLE":
                        Header(fields[0]);
                        break;
                    case "LUT_3D_SIZE":
                        Header(fields[0]);
                        if (fields.Length != 2 || !int.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out size) || size is < 2 or > 256)
                        {
                            throw Invalid("LUT_3D_SIZE must be an integer from 2 through 256.");
                        }

                        writer.Write(size);
                        break;
                    case "DOMAIN_MIN":
                    case "DOMAIN_MAX":
                        Header(fields[0]);
                        float expected = fields[0] == "DOMAIN_MIN" ? 0 : 1;
                        if (fields.Length != 4 || fields.Skip(1).Any(value => Number(value) != expected))
                        {
                            throw Invalid($"Expected {fields[0]} {expected} {expected} {expected}.");
                        }

                        break;
                    default:
                        if (size == 0 || fields.Length != 3 || ++count > size * size * size)
                        {
                            throw Invalid("Expected an RGB row within the declared 3D table.");
                        }

                        foreach (var field in fields)
                        {
                            float value = Number(field);
                            if (value < 0 || value > 1)
                            {
                                throw Invalid("LUT output must be between 0 and 1.");
                            }

                            writer.Write(BitConverter.HalfToUInt16Bits((Half)value));
                        }
                        writer.Write(BitConverter.HalfToUInt16Bits((Half)1));
                        break;
                }
            }
            if (size == 0 || count != size * size * size)
            {
                throw Invalid("The RGB row count must equal LUT_3D_SIZE cubed.");
            }

            // 定義域と点数を検証してから、変換済みの一時ファイルで出力を置き換える。
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
            var temporary = output + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var destination = File.Create(temporary))
                {
                    packed.WriteTo(destination);
                }

                File.Move(temporary, output, overwrite: true);
            }
            finally
            {
                File.Delete(temporary);
            }

            void Header(string key)
            {
                if (count > 0 || !headers.Add(key))
                {
                    throw Invalid($"Unexpected {key} header.");
                }
            }

            float Number(string token)
                => float.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && float.IsFinite(value)
                    ? value : throw Invalid($"Invalid finite number '{token}'.");
        }
    }
}
