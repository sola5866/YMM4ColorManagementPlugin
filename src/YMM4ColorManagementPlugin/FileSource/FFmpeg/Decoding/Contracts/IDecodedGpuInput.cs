using YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Gpu.D3D11.Submission;
// 復号器からGPU変換へ渡すコピー済みテクスチャーの契約を定義する。
using Vortice.Direct3D11;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.Memory;
using DxgiFormat = Vortice.DXGI.Format;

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
        DecodedGpuSurfaceViews? SurfaceViews => null;
    }

    // 復号コピー面と一緒に借りるビュー。パック形式では第 2 ビューを持たない。
    internal readonly struct DecodedGpuSurfaceViews
    {
        internal DxgiFormat Format { get; }
        internal ID3D11ShaderResourceView Luma { get; }
        internal ID3D11ShaderResourceView? Chroma { get; }
        internal nint Texture { get; }
        internal nint Device { get; }
        internal int Width { get; }
        internal int Height { get; }

        private DecodedGpuSurfaceViews(DxgiFormat format, ID3D11ShaderResourceView luma, ID3D11ShaderResourceView? chroma,
            nint texture, nint device, int width, int height)
        {
            Format = format;
            Luma = luma;
            Chroma = chroma;
            Texture = texture;
            Device = device;
            Width = width;
            Height = height;
        }

        // コピー面と各ビューの同一性は作成時に確かめ、コピー面の借用中に再利用する。
        internal static DecodedGpuSurfaceViews Create(ID3D11Device device, ID3D11Texture2D texture,
            DxgiFormat format, int width, int height, ID3D11ShaderResourceView luma, ID3D11ShaderResourceView? chroma)
        {
            var (lumaFormat, chromaFormat) = GetFormats(format);
            var planar420 = format is DxgiFormat.NV12 or DxgiFormat.P010 or DxgiFormat.P016;
            var packed422 = format is DxgiFormat.YUY2 or DxgiFormat.Y210 or DxgiFormat.Y216;
            if ((planar420 || packed422) && (width & 1) != 0 || planar420 && (height & 1) != 0)
            {
                throw new ArgumentException("The decoded GPU storage requires even dimensions.", nameof(texture));
            }

            ValidateTexture(device, texture, format, width, height);
            ValidateView(texture, luma, lumaFormat);
            if ((chromaFormat == DxgiFormat.Unknown) != (chroma is null))
            {
                throw new ArgumentException("The decoded GPU storage does not have the expected chroma view.", nameof(chroma));
            }

            if (chroma is not null)
            {
                ValidateView(texture, chroma, chromaFormat);
            }

            return new(format, luma, chroma, texture.NativePointer, device.NativePointer, width, height);
        }

        internal bool Matches(ID3D11Device device, ID3D11Texture2D texture, DxgiFormat format, int width, int height) =>
            Device != 0 && Device == device.NativePointer && Texture != 0 && Texture == texture.NativePointer
            && Format == format && Width == width && Height == height;

        internal static void ValidateTexture(ID3D11Device device, ID3D11Texture2D texture, DxgiFormat format, int width, int height)
        {
            if (texture.NativePointer == 0 || device.NativePointer == 0)
            {
                throw new ArgumentException("The input texture or device was released.", nameof(texture));
            }

            var description = texture.Description;
            if (width <= 0 || height <= 0 || description.Width != width || description.Height != height
                || description.Format != format || description.ArraySize != 1 || description.MipLevels != 1
                || description.SampleDescription.Count != 1 || (description.BindFlags & BindFlags.ShaderResource) == 0)
            {
                throw new ArgumentException("The input texture does not match the integer plane layout.", nameof(texture));
            }

            using var actualDevice = texture.Device.QueryInterface<ID3D11Device>();
            if (actualDevice.NativePointer != device.NativePointer)
            {
                throw new NotSupportedException("The decoded GPU input belongs to another D3D11 device.");
            }
        }

        internal static void ValidateView(ID3D11Texture2D texture, ID3D11ShaderResourceView view, DxgiFormat format)
        {
            if (view is not { NativePointer: not 0 })
            {
                throw new ArgumentException("The shader view is unavailable.", nameof(view));
            }

            var description = view.Description;
            using var resource = view.Resource;
            if (resource.NativePointer != texture.NativePointer || description.Format != format
                || description.ViewDimension != Vortice.Direct3D.ShaderResourceViewDimension.Texture2D
                || description.Texture2D.MostDetailedMip != 0 || description.Texture2D.MipLevels != 1)
            {
                throw new ArgumentException("The input view does not match the integer texture subresource.", nameof(view));
            }
        }

        internal static (DxgiFormat Luma, DxgiFormat Chroma) GetFormats(DxgiFormat format) => format switch
        {
            DxgiFormat.NV12 => (DxgiFormat.R8_UNorm, DxgiFormat.R8G8_UNorm),
            DxgiFormat.P010 or DxgiFormat.P016 => (DxgiFormat.R16_UNorm, DxgiFormat.R16G16_UNorm),
            DxgiFormat.YUY2 or DxgiFormat.AYUV => (DxgiFormat.R8G8B8A8_UNorm, DxgiFormat.Unknown),
            DxgiFormat.Y210 or DxgiFormat.Y216 or DxgiFormat.Y416 => (DxgiFormat.R16G16B16A16_UNorm, DxgiFormat.Unknown),
            DxgiFormat.Y410 => (DxgiFormat.R10G10B10A2_UNorm, DxgiFormat.Unknown),
            DxgiFormat.B8G8R8A8_UNorm or DxgiFormat.R8G8B8A8_UNorm or DxgiFormat.R10G10B10A2_UNorm =>
                (format, DxgiFormat.Unknown),
            _ => throw new NotSupportedException("The decoded GPU storage is unsupported."),
        };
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
        IDecodedGpuInput BorrowForSubmission(ID3D11Device device, nint immediateContextIdentity)
        {
            D3D11CompletionBudget? budget = null;
            return BorrowForSubmission(device, immediateContextIdentity, ref budget, default);
        }
        IDecodedGpuInput BorrowForSubmission(ID3D11Device device, nint immediateContextIdentity,
            ref D3D11CompletionBudget? budget, CancellationToken cancellationToken);
        bool CanConfirmAfterConversion(DecodedCopyFenceProof proof);
        void ConfirmCopyCompletion();
        void ConfirmCopyCompletionAfterConversion(DecodedCopyFenceProof completed,
            D3D11CompletionDeadline? deadline = null, CancellationToken cancellationToken = default) => ConfirmCopyCompletion();
        IQueuedDecodedGpuInput? RetainForCompletion();
        void ThrowIfCancellationRequested();
    }

    // 読み取った面と、その変換が通過した即時キューのフェンス値。
    internal readonly record struct DecodedCopyFenceProof(object? Timeline, ulong Value, nint Texture);

    internal sealed record DeferredGpuCopyRequest(
        CancellationToken RequestCancellation,
        CancellationToken DecoderShutdown,
        Action<Exception> ReportFailure,
        CancellationToken CreationCancellation = default);
}
