using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Publication.Contracts;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Gpu.D3D11.Submission;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Planning;
using YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Publication.VideoOutput
{
    internal sealed partial class StandardSrgbVideoFrame : IDisposable
    {
        private Worker.Surface? surface;
        private RawVideoFrame? publication;

        internal (int Primaries, int Transfer) SourceColor { get; }
        internal ID2D1Bitmap1 Bitmap => publication?.Pixels is ID2D1Bitmap1 bitmap ? bitmap : Current.Bitmap;
        private Worker.Surface Current => surface ?? throw new ObjectDisposedException(nameof(StandardSrgbVideoFrame));

        internal static Action<D3D11DeviceSubmissionOwner>? BeforeSrgbDispatchForTests;
        internal static Action<ID2D1DeviceContext>? BeforeEndDrawForTests;
        internal static Action<ID2D1Bitmap1>? BeforeBitmapReturnForTests;

        private StandardSrgbVideoFrame(Worker.Surface surface, (int, int) color = default)
        {
            this.surface = surface;
            SourceColor = color;
        }

        private StandardSrgbVideoFrame(RawVideoFrame publication, (int, int) color)
        {
            this.publication = publication;
            SourceColor = color;
        }

        private static readonly Lazy<byte[]> quantizationShader = new(() => ReadShader("QuantizeVideoRgb"));
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<(int, int), byte[]> shaders = new();
        private static byte[] Shader(ResolvedSourceColor color) => shaders.GetOrAdd(((int)color.Primaries, (int)color.Transfer), _ =>
        {
            var primaries = color.Primaries switch
            {
                YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Contracts.DecodedColorPrimaries.Bt709 => "bt709",
                YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Contracts.DecodedColorPrimaries.Bt2020 => "bt2020",
                YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Contracts.DecodedColorPrimaries.Smpte170M => "smpte170m",
                YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Contracts.DecodedColorPrimaries.Bt470Bg => "bt470bg",
                _ => throw new NotSupportedException("standalone-video-primaries"),
            };
            var transfer = color.Transfer switch
            {
                YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Contracts.DecodedColorTransfer.Bt709 or YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Contracts.DecodedColorTransfer.Smpte170M => "gamma-2.4",
                YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Contracts.DecodedColorTransfer.Srgb => "srgb",
                YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Contracts.DecodedColorTransfer.Pq => "pq",
                YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Contracts.DecodedColorTransfer.Hlg => "hlg",
                _ => throw new NotSupportedException("standalone-video-transfer"),
            };
            return ReadShader(primaries + "-d65-" + transfer);
        });

        private static byte[] ReadShader(string name) => ShaderBytecodeResource.Read(typeof(StandardSrgbVideoFrame).Assembly,
            $"YMM4ColorManagementPlugin.FileSource.FFmpeg.StandaloneShaders.{name}.cso");

        internal void Quarantine()
        {
            Interlocked.Exchange(ref publication, null)?.Quarantine();
            Volatile.Read(ref surface)?.Quarantine(this);
        }

        internal StandardSrgbVideoFrame Retain()
        {
            if (Volatile.Read(ref publication) is { } raw)
            {
                return new(raw.Retain(), SourceColor);
            }

            var current = Current;
            var frame = new StandardSrgbVideoFrame(current, SourceColor);
            current.Retain(this);
            return frame;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref publication, null) is { } raw)
            {
                try
                {
                    BeforeBitmapReturnForTests?.Invoke((ID2D1Bitmap1)raw.Pixels);
                }
                catch
                {
                    raw.Quarantine();
                    throw;
                }
                finally { raw.Dispose(); }
                return;
            }

            var current = Interlocked.Exchange(ref surface, null);
            if (current is null)
            {
                return;
            }

            try
            {
                BeforeBitmapReturnForTests?.Invoke(current.Bitmap);
            }
            catch
            {
                current.Quarantine();
                throw;
            }
            finally { current.Release(); }
        }
    }
}
