namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Planning.Plans
{
    /// <summary>実際に使う出力コンテナーと FastStart の適用結果です。</summary>
    internal sealed record ResolvedOutputTarget(ContainerDescriptor Container, bool FastStartEnabled);
}
