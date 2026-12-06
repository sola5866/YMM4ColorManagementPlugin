namespace YMM4ColorManagementPlugin.PluginApi.Color
{
    /// <summary>検証済みの scalar-expression-v1 の構文木です。条件式の子ノードは順序を保ち、未評価のまま保持します。</summary>
    internal sealed class ScalarAstNode
    {
        public const int MaximumNodes = 4096;
        public const int MaximumDepth = 64;
        public const int MaximumExpressionBytes = 65536;

        public ScalarAstNode(string op, bool boolean, double number, params ScalarAstNode[] children)
        {
            ArgumentNullException.ThrowIfNull(op);
            ArgumentNullException.ThrowIfNull(children);
            var copy = (ScalarAstNode[])children.Clone();
            if (copy.Any(n => n is null))
            {
                throw new ArgumentException("color-expression-null-child", nameof(children));
            }

            RequireFloat(number);
            var arity = op switch
            {
                "constant" or "x" => 0,
                "neg" or "abs" or "sign" or "sqrt" or "log" or "log2" or "log10" or "exp" or "exp2" => 1,
                "+" or "-" or "*" or "/" or "<" or "<=" or ">" or ">=" or "==" or "!=" or "pow" or "min" or "max" => 2,
                "?:" => 3,
                _ => throw new ArgumentException("color-expression-operation", nameof(op)),
            };
            var comparison = op is "<" or "<=" or ">" or ">=" or "==" or "!=";
            if (copy.Length != arity || boolean != comparison || op != "constant" && number != 0 ||
                (op == "?:" ? !copy[0].Boolean || copy[1].Boolean || copy[2].Boolean : copy.Any(n => n.Boolean)))
            {
                throw new ArgumentException("color-expression-node-shape");
            }

            Height = 1 + (copy.Length == 0 ? 0 : copy.Max(n => n.Height));
            NodeCount = 1 + copy.Sum(n => n.NodeCount);
            if (Height > MaximumDepth || NodeCount > MaximumNodes)
            {
                throw new ArgumentException("color-expression-tree-limit");
            }

            Op = op;
            Boolean = boolean;
            Number = number;
            Children = Array.AsReadOnly(copy);
        }
        public string Op
        {
            get;
        }
        public bool Boolean
        {
            get;
        }
        public double Number
        {
            get;
        }
        public IReadOnlyList<ScalarAstNode> Children
        {
            get;
        }
        public int Height
        {
            get;
        }
        public int NodeCount
        {
            get;
        }
        internal static void RequireFloat(double value)
        {
            var narrowed = (float)value;
            if (!float.IsFinite(narrowed) || value != 0 && narrowed == 0)
            {
                throw new ArgumentException("color-expression-constant-outside-float32");
            }
        }
    }
}
