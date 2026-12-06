namespace YMM4ColorManagementPlugin.ColorModel.Compilation.Scalar
{
    internal sealed class ScalarNode
    {
        internal ScalarNode(string op, bool boolean, double number, params ScalarNode[] children)
        {
            Op = op;
            Boolean = boolean;
            Number = number;
            Children = Array.AsReadOnly((ScalarNode[])children.Clone());
            Height = children.Length == 0 ? 1 : 1 + children.Max(child => child.Height);
            // 演算の連鎖でも木が深くなるため、構文解析の再帰とは別に高さを制限する。
            if (Height > 64)
            {
                throw new FormatException("color-expression-depth-limit");
            }
        }
        internal ScalarNode(string parameterName) : this("parameter", false, 0) { ParameterName = parameterName; }
        internal string? ParameterName
        {
            get;
        }
        internal string Op
        {
            get;
        }
        internal bool Boolean
        {
            get;
        }
        internal double Number
        {
            get;
        }
        internal IReadOnlyList<ScalarNode> Children
        {
            get;
        }
        internal int Height
        {
            get;
        }
    }
}
