namespace YMM4ColorManagementPlugin.FileSource.WIC.Decoding.Contracts
{
    internal enum EmbeddedImageIccState
    {
        Absent, Retrieved, Failed
    }

    // 元のコンテナーから取得した ICC の状態を保持する。WIC が補った色コンテキストは入力プロファイルに含めない。
    internal sealed record ImageColorDeclarations(EmbeddedImageIccState IccState, bool ExternalProfile);
}
