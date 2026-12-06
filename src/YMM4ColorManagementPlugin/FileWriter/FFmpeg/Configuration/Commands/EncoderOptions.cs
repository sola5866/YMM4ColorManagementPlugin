using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Configuration.Commands
{
    internal enum OptionStream
    {
        Video, Audio, Container
    }

    /// <summary>許可した引数の書式だけを解析します。シェルによる実行や展開は行いません。</summary>
    internal sealed class EncoderOptions
    {
        private static readonly string[] Speeds = ["ultrafast", "superfast", "veryfast", "faster", "fast", "medium", "slow", "slower", "veryslow"];
        public IReadOnlyDictionary<string, string> Values
        {
            get;
        }
        private EncoderOptions(Dictionary<string, string> values) => Values = new ReadOnlyDictionary<string, string>(values);

        public static EncoderOptions Parse(string text, OptionStream stream, bool hevc)
        {
            var tokens = Tokenize(text);
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            for (var i = 0; i < tokens.Count; i += 2)
            {
                var key = CanonicalKey(tokens[i], stream);
                if (i + 1 == tokens.Count)
                {
                    throw new FormatException($"Missing value: {tokens[i]}");
                }

                var value = tokens[i + 1];
                if (!values.TryAdd(key, value))
                {
                    throw new FormatException($"Duplicate option: {key}");
                }

                switch (key)
                {
                    case "preset":
                        if (!Speeds.Contains(value, StringComparer.Ordinal))
                        {
                            throw new FormatException("Unsupported encoding speed.");
                        }

                        break;
                    case "crf":
                        Number(value, 0, 51);
                        break;
                    case "b:v":
                    case "b:a":
                        Bitrate(value);
                        break;
                    case "g":
                        Integer(value, 1, 1000000);
                        break;
                    case "bf":
                        Integer(value, 0, 16);
                        break;
                    case "cutoff":
                        Integer(value, 0, 96000);
                        break;
                    case "aac_coder":
                        if (value is not "twoloop" and not "fast")
                        {
                            throw new FormatException("Unsupported AAC coder.");
                        }

                        break;
                    case "x265-params":
                        if (!hevc)
                        {
                            throw new FormatException("x265 options require HEVC.");
                        }

                        ValidateX265(value);
                        break;
                    case "movflags":
                        if (value is not "faststart" and not "+faststart")
                        {
                            throw new FormatException("Only faststart is supported.");
                        }

                        break;
                    default:
                        throw new FormatException($"Unsupported option: {key}");
                }
            }
            if (values.ContainsKey("crf") && values.ContainsKey("b:v"))
            {
                throw new FormatException("CRF and video bitrate cannot be combined.");
            }

            return new EncoderOptions(values);
        }

        private static string CanonicalKey(string token, OptionStream stream)
        {
            // 出力ストリームは一つなので、定義済みの別名と完全に一致する指定だけを受け付ける。
            return (stream, token) switch
            {
                (OptionStream.Video, "-preset" or "-preset:v" or "-preset:v:0") => "preset",
                (OptionStream.Video, "-crf" or "-crf:v" or "-crf:v:0") => "crf",
                (OptionStream.Video, "-b:v" or "-b:v:0" or "-vb") => "b:v",
                (OptionStream.Video, "-x265-params" or "-x265-params:v" or "-x265-params:v:0") => "x265-params",
                (OptionStream.Audio, "-b:a" or "-b:a:0" or "-ab") => "b:a",
                (OptionStream.Video, "-g" or "-g:v" or "-g:v:0") => "g",
                (OptionStream.Video, "-bf" or "-bf:v" or "-bf:v:0") => "bf",
                (OptionStream.Audio, "-aac_coder") => "aac_coder",
                (OptionStream.Audio, "-cutoff" or "-cutoff:a" or "-cutoff:a:0") => "cutoff",
                (OptionStream.Container, "-movflags") => "movflags",
                _ => throw new FormatException($"This option is not allowed in {stream}: {token}"),
            };
        }

        private static void ValidateX265(string text)
        {
            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var pair in text.Split(':'))
            {
                var parts = pair.Split('=');
                if (parts.Length != 2 || !keys.Add(parts[0]))
                {
                    throw new FormatException("Invalid or duplicate x265 parameter.");
                }

                switch (parts[0])
                {
                    case "aq-mode":
                        Integer(parts[1], 0, 4);
                        break;
                    case "aq-strength":
                        Number(parts[1], 0, 3);
                        break;
                    case "psy-rd":
                        Number(parts[1], 0, 5);
                        break;
                    case "psy-rdoq":
                        Number(parts[1], 0, 50);
                        break;
                    case "rd":
                        Integer(parts[1], 0, 6);
                        break;
                    case "rdoq-level":
                        Integer(parts[1], 0, 2);
                        break;
                    case "bframes":
                        Integer(parts[1], 0, 16);
                        break;
                    case "ref":
                        Integer(parts[1], 1, 16);
                        break;
                    default:
                        throw new FormatException($"Unsupported x265 parameter: {parts[0]}");
                }
            }
        }

        internal static double Number(string value, double min, double max)
        {
            if (!double.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var n)
                || !double.IsFinite(n) || n < min || n > max)
            {
                throw new FormatException($"Expected a number between {min} and {max}.");
            }

            return n;
        }

        private static void Integer(string value, int min, int max)
        {
            if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var n) || n < min || n > max)
            {
                throw new FormatException($"Expected an integer between {min} and {max}.");
            }
        }

        internal static long Bitrate(string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                throw new FormatException("Bitrate is empty.");
            }

            var scale = value[^1] switch
            {
                'k' or 'K' => 1000L,
                'm' or 'M' => 1000000L,
                _ => 1L
            };
            var number = scale == 1 ? value : value[..^1];
            var result = Number(number, 1, 1000000000) * scale;
            if (result > 1000000000 || result != Math.Truncate(result))
            {
                throw new FormatException("Bitrate is out of range.");
            }

            return (long)result;
        }

        internal static IReadOnlyList<string> Tokenize(string text)
        {
            ArgumentNullException.ThrowIfNull(text);
            if (text.Length > 8192)
            {
                throw new FormatException("Additional options are too long.");
            }

            var result = new List<string>();
            var current = new StringBuilder();
            char quote = '\0';
            var started = false;
            foreach (var c in text)
            {
                if (char.IsControl(c) && !char.IsWhiteSpace(c))
                {
                    throw new FormatException("Control characters are not supported.");
                }

                if (quote != '\0')
                {
                    if (c == quote)
                    {
                        quote = '\0';
                    }
                    else
                    {
                        current.Append(c);
                    }

                    continue;
                }
                if (c is '\'' or '"')
                {
                    quote = c;
                    started = true;
                }
                else if (char.IsWhiteSpace(c))
                {
                    if (started)
                    {
                        result.Add(current.ToString());
                        current.Clear();
                        started = false;
                    }
                }
                else
                {
                    current.Append(c);
                    started = true;
                }
            }
            if (quote != '\0')
            {
                throw new FormatException("Unclosed quotation mark.");
            }

            if (started)
            {
                result.Add(current.ToString());
            }

            return result.AsReadOnly();
        }
    }
}
