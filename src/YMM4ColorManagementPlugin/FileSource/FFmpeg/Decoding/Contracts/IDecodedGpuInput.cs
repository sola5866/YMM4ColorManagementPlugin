// 復号器からGPU変換へ渡すコピー済みテクスチャーの契約を定義する。
using Vortice.Direct3D11;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.Memory;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Contracts
{
    // FFmpeg に依存しない受け渡し契約。コピーしたテクスチャは
    // 受け手が借用を返すまでコピー元が所有する。デコーダーのサーフェスは公開しない。
    internal interface IDecodedGpuInput : IDisposable
    {
        ID3D11Texture2D Texture
        {
            get;
        }
        int Width
        {
            get;
        }
        int Height
        {
            get;
        }
        int Subresource
        {
            get;
        }
        InputMemoryShare? PhysicalMemory => null;
    }

    // キュー順序を保証できる内部経路。通常の Texture はコピー完了後に参照できる。
    // コマンドの順序を保証する GPU の利用側だけが、テクスチャの独立参照を借用できる。
    internal interface IQueuedDecodedGpuInput : IDecodedGpuInput
    {
        bool IsCancellationRequested
        {
            get;
        }
        ID3D11Device RetainProducerDevice();
        IDecodedGpuInput BorrowForSubmission(ID3D11Device device, nint immediateContextIdentity);
        void ConfirmCopyCompletion();
        void ThrowIfCancellationRequested();
    }

    internal sealed record DeferredGpuCopyRequest(
        CancellationToken RequestCancellation,
        CancellationToken DecoderShutdown,
        Action<Exception> ReportFailure,
        CancellationToken CreationCancellation = default);
}
