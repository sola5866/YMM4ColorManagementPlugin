using System.Globalization;
using System.Text;

namespace YMM4ColorManagementPlugin.ColorModel.Compilation.Scalar
{
    /// <summary>伝達関数の式を字句に分け、演算子の優先順位と数値・真偽値の規則に従って構文木を作ります。</summary>
    internal sealed class ScalarParser
    {
        private readonly string source;
        private readonly Dictionary<string, double> parameters;
        private readonly HashSet<string> symbolic;
        private int position, count, recursion;
        private string token = "";
        private static readonly Dictionary<string, int> Functions = new(StringComparer.Ordinal)
        {
            ["abs"] = 1,
            ["sign"] = 1,
            ["pow"] = 2,
            ["sqrt"] = 1,
            ["min"] = 2,
            ["max"] = 2,
            ["log"] = 1,
            ["log2"] = 1,
            ["log10"] = 1,
            ["exp"] = 1,
            ["exp2"] = 1
        };
        // 優先順位の低い順。Binary は強く結び付く部分式を一段先のレベルで読む。
        private static readonly string[][] Operators = [["==", "!="], ["<", "<=", ">", ">="], ["+", "-"], ["*", "/"]];

        internal ScalarParser(string source, IReadOnlyDictionary<string, double>? parameters, IReadOnlySet<string>? symbolic = null)
        {
            ArgumentNullException.ThrowIfNull(source);
            this.source = source;
            if (Encoding.UTF8.GetByteCount(source) > 65536)
            {
                throw Error("string-limit");
            }

            this.parameters = new(StringComparer.Ordinal);
            if (parameters is not null)
            {
                foreach (var (name, value) in parameters)
                {
                    if (!IsIdentifier(name) || name.Length > 128 || name == "x" || Functions.ContainsKey(name))
                    {
                        throw Error("parameter-name");
                    }

                    RequireFloat(value);
                    if (!this.parameters.TryAdd(name, value))
                    {
                        throw Error("duplicate-parameter");
                    }

                    if (this.parameters.Count > 4096)
                    {
                        throw Error("parameter-limit");
                    }
                }
            }

            this.symbolic = symbolic is null ? [] : new(symbolic, StringComparer.Ordinal);
            if (this.symbolic.Any(name => !this.parameters.ContainsKey(name)))
            {
                throw Error("undeclared-symbolic-parameter");
            }

            Next();
        }

        internal static bool IsIdentifier(string text) => !string.IsNullOrEmpty(text)
            && (char.IsAsciiLetter(text[0]) || text[0] == '_')
            && text.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');
        internal static void RequireFloat(double number)
        {
            if (!double.IsFinite(number) || !float.IsFinite((float)number) || number != 0 && (float)number == 0)
            {
                throw new FormatException("color-expression-constant-outside-float32");
            }
        }
        private FormatException Error(string reason = "syntax") => new($"color-expression-{reason}:{position}");
        private ScalarNode Node(string op, bool boolean, params ScalarNode[] children)
        {
            if (++count > 4096)
            {
                throw Error("node-limit");
            }

            return new(op, boolean, 0, children);
        }
        private ScalarNode Constant(double number)
        {
            RequireFloat(number);
            if (++count > 4096)
            {
                throw Error("node-limit");
            }

            return new("constant", false, number);
        }
        internal ScalarNode Parse()
        {
            var result = Conditional();
            // 伝達関数の結果は数値に限る。比較の真偽値は条件式の中で使う。
            if (token.Length != 0 || result.Boolean)
            {
                throw Error("numeric-result-required");
            }

            return result;
        }
        private ScalarNode Conditional()
        {
            var node = Binary(0);
            if (Take("?"))
            {
                if (++recursion > 64)
                {
                    throw Error("parse-depth-limit");
                }

                try
                {
                    if (!node.Boolean)
                    {
                        throw Error("boolean-condition-required");
                    }

                    var yes = Conditional();
                    Require(":");
                    var no = Conditional();
                    if (yes.Boolean || no.Boolean)
                    {
                        throw Error("numeric-branches-required");
                    }

                    node = Node("?:", false, node, yes, no);
                }
                finally { recursion--; }
            }
            return node;
        }
        private ScalarNode Binary(int level)
        {
            if (level == Operators.Length)
            {
                return Unary();
            }

            var node = Binary(level + 1);
            while (Operators[level].Contains(token))
            {
                var op = token;
                Next();
                var right = Binary(level + 1);
                if (node.Boolean || right.Boolean)
                {
                    throw Error("numeric-operands-required");
                }

                node = Node(op, level < 2, node, right);
            }
            return node;
        }
        private ScalarNode Unary()
        {
            // 括弧や単項演算子が重なる式は、構文木を作る前に再帰の深さを制限する。
            if (++recursion > 64)
            {
                throw Error("parse-depth-limit");
            }

            try
            {
                if (Take("+"))
                {
                    var node = Unary();
                    if (node.Boolean)
                    {
                        throw Error();
                    }

                    return node;
                }

                if (Take("-"))
                {
                    var node = Unary();
                    if (node.Boolean)
                    {
                        throw Error();
                    }

                    return Node("neg", false, node);
                }

                if (Take("("))
                {
                    var node = Conditional();
                    Require(")");
                    return node;
                }

                if (token == "x")
                {
                    Next();
                    return Node("x", false);
                }

                if (parameters.TryGetValue(token, out var value))
                {
                    var name = token;
                    Next();
                    if (symbolic.Contains(name))
                    {
                        if (++count > 4096)
                        {
                            throw Error("node-limit");
                        }

                        return new ScalarNode(name);
                    }

                    return Constant(value);
                }
                if (Functions.TryGetValue(token, out var arity))
                {
                    var op = token;
                    Next();
                    Require("(");
                    var children = new ScalarNode[arity];
                    for (var i = 0; i < arity; i++)
                    {
                        if (i > 0)
                        {
                            Require(",");
                        }

                        children[i] = Conditional();
                        if (children[i].Boolean)
                        {
                            throw Error("numeric-argument-required");
                        }
                    }
                    Require(")");
                    return Node(op, false, children);
                }
                // 数値の先頭を数字か小数点に限り、NaN のような名前付きの値を除外する。
                if (token.Length == 0 || !(char.IsAsciiDigit(token[0]) || token[0] == '.')
                    || !double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out value))
                {
                    throw Error();
                }

                var exponent = token.IndexOfAny(['e', 'E']);
                var significand = exponent < 0 ? token.AsSpan() : token.AsSpan(0, exponent);
                if (value == 0 && significand.ContainsAny("123456789".AsSpan()))
                {
                    throw Error("constant-underflow");
                }

                Next();
                return Constant(value);
            }
            finally { recursion--; }
        }
        private bool Take(string expected)
        {
            if (token != expected)
            {
                return false;
            }

            Next();
            return true;
        }

        private void Require(string expected)
        {
            if (!Take(expected))
            {
                throw Error();
            }
        }
        private void Next()
        {
            while (position < source.Length && char.IsWhiteSpace(source[position]))
            {
                position++;
            }

            if (position == source.Length)
            {
                token = "";
                return;
            }
            var start = position;
            var c = source[position++];
            if (char.IsAsciiLetter(c) || c == '_')
            {
                while (position < source.Length && (char.IsAsciiLetterOrDigit(source[position]) || source[position] == '_'))
                {
                    position++;
                }
            }
            else if (char.IsAsciiDigit(c) || c == '.')
            {
                while (position < source.Length && (char.IsAsciiDigit(source[position]) || source[position] == '.'))
                {
                    position++;
                }

                if (position < source.Length && source[position] is 'e' or 'E')
                {
                    position++;
                    if (position < source.Length && source[position] is '+' or '-')
                    {
                        position++;
                    }

                    while (position < source.Length && char.IsAsciiDigit(source[position]))
                    {
                        position++;
                    }
                }
            }
            else if (c is '<' or '>' or '=' or '!')
            {
                if (position < source.Length && source[position] == '=')
                {
                    position++;
                }
            }
            token = source[start..position];
        }
    }
}
