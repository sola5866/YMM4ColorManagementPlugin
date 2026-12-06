namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Configuration
{
    /// <summary>プリセットが保持する入力文字列です。無効な項目の未確定入力を含み、エンコーダーには渡しません。</summary>
    internal sealed record MetadataInputState(string Rx, string Ry, string Gx, string Gy, string Bx, string By,
        string Wx, string Wy, string MasterMin, string MasterMax, string MaxCll, string MaxFall)
    {
        internal IEnumerable<KeyValuePair<string, string>> Fields => new Dictionary<string, string>
        {
            [nameof(Rx)] = Rx,
            [nameof(Ry)] = Ry,
            [nameof(Gx)] = Gx,
            [nameof(Gy)] = Gy,
            [nameof(Bx)] = Bx,
            [nameof(By)] = By,
            [nameof(Wx)] = Wx,
            [nameof(Wy)] = Wy,
            [nameof(MasterMin)] = MasterMin,
            [nameof(MasterMax)] = MasterMax,
            [nameof(MaxCll)] = MaxCll,
            [nameof(MaxFall)] = MaxFall,
        };
        internal void Validate()
        {
            if (Fields.Any(p => p.Value is null || p.Value.Length > 128))
            {
                throw new FormatException("Metadata input text is too long.");
            }
        }
    }
}
