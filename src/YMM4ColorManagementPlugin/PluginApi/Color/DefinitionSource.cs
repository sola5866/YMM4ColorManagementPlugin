namespace YMM4ColorManagementPlugin.PluginApi.Color
{
    /// <summary>
    /// 変更不可の定義テキストと、それに厳密に対応するスコープ付き参照です。生成時にテキスト長を制限します。
    /// 利用側はコンパイルする前に、定義を正規化・検証してダイジェストを照合します。
    /// ここで保持するのは定義と参照だけで、プロジェクト、解決器の登録、ネイティブ資源、コンパイルの権限を含みません。
    /// </summary>
    internal sealed class DefinitionSource
    {
        public DefinitionSource(EncodingReference reference, string json)
        {
            ArgumentNullException.ThrowIfNull(reference);
            ArgumentNullException.ThrowIfNull(json);
            if (string.IsNullOrWhiteSpace(json) || System.Text.Encoding.UTF8.GetByteCount(json) > 1024 * 1024)
            {
                throw new ArgumentException("A definition source requires nonempty JSON within 1 MiB.", nameof(json));
            }

            Reference = reference;
            Json = json;
        }
        public EncodingReference Reference
        {
            get;
        }
        public string Json
        {
            get;
        }
    }

    /// <summary>
    /// 操作に必要な間だけ借用する参照です。スコープ・ID・ダイジェストが一致する定義を解決します。
    /// 別の所有者への代替や I/O・再読込は行わず、借用中は定義の内容を保持します。
    /// 利用側は準備の前に到達可能な定義をすべて検証して確定します。この参照から画像や GPU を使用する権限は得られません。
    /// </summary>
    internal interface IColorDefinitionView
    {
        DefinitionSource Resolve(EncodingReference reference);
    }
}
