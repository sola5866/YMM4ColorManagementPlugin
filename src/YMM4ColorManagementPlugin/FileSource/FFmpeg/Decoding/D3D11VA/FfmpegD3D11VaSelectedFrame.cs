// 表示対象として選んだD3D11VAフレームの復号表面を保持する。
using FFmpeg.AutoGen;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Diagnostics;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Runtime;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Gpu.D3D11
{
    // 共通の PTS 選択器が要求フレームかどうかを判定するまで、
    // 直前の表示候補のデコーダーサーフェスだけを保持する。
    internal sealed unsafe class FfmpegD3D11VaSelectedFrame : IDisposable
    {
        private AVFrame* frame;

        internal FfmpegD3D11VaSelectedFrame(AVFrame* source)
        {
            if (!FfmpegD3D11VaDecoder.IsHardwareFrame(source))
            {
                throw new ArgumentException("A retained GPU decode candidate must be a D3D11VA frame.", nameof(source));
            }

            frame = ffmpeg.av_frame_clone(source);
            if (frame is null)
            {
                throw new OutOfMemoryException("FFmpeg could not retain the selected frame candidate.");
            }

            FfmpegNativeOwnership.FrameAcquired();
            VideoInputResourceInventory.HardwareFrameStarted();
        }

        internal AVFrame* Frame => frame is null
            ? throw new ObjectDisposedException(nameof(FfmpegD3D11VaSelectedFrame))
            : frame;

        public void Dispose()
        {
            if (frame is null)
            {
                return;
            }

            var owned = frame;
            frame = null;
            ffmpeg.av_frame_free(&owned);
            VideoInputResourceInventory.HardwareFrameStopped();
            FfmpegNativeOwnership.FrameReleased();
        }
    }
}
