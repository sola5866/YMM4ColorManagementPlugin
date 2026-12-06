namespace YMM4ColorManagementPlugin.PluginApi.Color
{
    /// <summary>行優先で並べた float32 の係数です。色の処理方針やネイティブのストレージは保持しません。</summary>
    internal sealed class Matrix3x3Values
    {
        public Matrix3x3Values(IReadOnlyList<float> values)
        {
            ArgumentNullException.ThrowIfNull(values);
            if (values.Count != 9)
            {
                throw new ArgumentException("color-plan-matrix-shape", nameof(values));
            }

            var copy = values.ToArray();
            if (copy.Any(v => !float.IsFinite(v)))
            {
                throw new ArgumentException("color-plan-matrix-nonfinite", nameof(values));
            }

            Values = Array.AsReadOnly(copy);
        }
        public IReadOnlyList<float> Values
        {
            get;
        }
    }
}
