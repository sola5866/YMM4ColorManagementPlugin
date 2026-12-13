using Vortice.Direct3D11;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Encoding.Runtime
{
    internal sealed record NativeVideoFactory(Func<string, bool> Verify,
        Func<ID3D11Device, ResolvedEncodingPlan, string, bool, int, INativeVideoEncoder> Open);

    /// <summary>エンコーダーから借りる1枚分の書込先です。送信後の再利用はエンコーダーが管理します。</summary>
    internal readonly record struct NativeTextureTarget(ID3D11UnorderedAccessView Luma, ID3D11UnorderedAccessView Chroma);

    internal interface INativeVideoEncoder : IDisposable
    {
        NativeTextureTarget Acquire(CancellationToken token);
        void Send(long pts, CancellationToken token);
        void Complete(CancellationToken token);
        void AbortOutput();
    }
}
