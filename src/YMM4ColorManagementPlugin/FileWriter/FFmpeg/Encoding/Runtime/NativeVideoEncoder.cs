using Vortice.Direct3D11;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Encoding.Runtime
{
    internal readonly record struct NativeRuntimeCheck(bool Compatible, string Reason, string? Detail = null, bool CanQueryPixelFormats = false);

    internal sealed record NativeVideoFactory(Func<string, NativeRuntimeCheck> Verify,
        Func<ID3D11Device, ResolvedEncodingPlan, string, int, INativeVideoEncoder> Open);

    /// <summary>エンコーダーから借りる1枚分の書込先です。送信後の再利用はエンコーダーが管理します。</summary>
    internal readonly record struct NativeTextureTarget(ID3D11UnorderedAccessView Luma, ID3D11UnorderedAccessView Chroma);

    /// <summary>エンコーダーが面を保持しているため、予約を返さず隔離する必要があります。</summary>
    internal sealed class NativeSurfacesInUseException(string message, Exception? inner = null) : IOException(message, inner);

    internal interface INativeVideoEncoder : IDisposable
    {
        string? InputCapability => null;
        long? AcceptedFrames => null;
        NativeTextureTarget Acquire(CancellationToken token);
        void Send(long pts, CancellationToken token);
        void Complete(CancellationToken token);
        void AbortOutput();
    }
}
