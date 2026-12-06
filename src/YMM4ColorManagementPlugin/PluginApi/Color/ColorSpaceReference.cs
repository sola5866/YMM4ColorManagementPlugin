namespace YMM4ColorManagementPlugin.PluginApi.Color
{
    /// <summary>保存する参照はスコープと ID を保持します。実行時に使う定義のダイジェストは別に解決します。</summary>
    internal sealed record ColorSpaceReference
    {
        public ColorSpaceReference(DefinitionScope scope, string id)
        {
            if (!Enum.IsDefined(scope))
            {
                throw new ArgumentOutOfRangeException(nameof(scope));
            }

            ArgumentNullException.ThrowIfNull(id);
            if (id.Length is < 1 or > 128 || !char.IsAsciiLetterOrDigit(id[0]) ||
                id.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-' or '.')))
            {
                throw new ArgumentException("A definition ID requires 1–128 ASCII identifier characters.", nameof(id));
            }

            Scope = scope;
            Id = id;
        }

        public DefinitionScope Scope
        {
            get;
        }
        public string Id
        {
            get;
        }
    }
}
