namespace YMM4ColorManagementPlugin.PluginApi.Color
{
    /// <summary>指定のスコープに ID がなくても、別のスコープは検索しません。</summary>
    internal enum DefinitionScope
    {
        Catalog, Project, Item
    }

    /// <summary>色の定義を指す変更不可の参照です。プロジェクト、デバイス、登録先の識別情報は含みません。</summary>
    internal sealed record EncodingReference
    {
        public EncodingReference(DefinitionScope scope, string id, string digest)
        {
            if (!Enum.IsDefined(scope))
            {
                throw new ArgumentOutOfRangeException(nameof(scope));
            }

            ArgumentNullException.ThrowIfNull(id);
            ArgumentNullException.ThrowIfNull(digest);
            ValidateId(id);
            if (digest.Length != 64 || digest.Any(c => !char.IsAsciiHexDigit(c)))
            {
                throw new ArgumentException("A definition digest must be a SHA-256 hexadecimal value.", nameof(digest));
            }

            Scope = scope;
            Id = id;
            Digest = digest.ToLowerInvariant();
        }
        internal static void ValidateId(string id)
        {
            if (id.Length is < 1 or > 128 || !char.IsAsciiLetterOrDigit(id[0])
                || id.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-' or '.')))
            {
                throw new ArgumentException("A definition ID requires 1–128 ASCII identifier characters.", nameof(id));
            }
        }
        public DefinitionScope Scope
        {
            get;
        }
        public string Id
        {
            get;
        }
        public string Digest
        {
            get;
        }
    }
}
