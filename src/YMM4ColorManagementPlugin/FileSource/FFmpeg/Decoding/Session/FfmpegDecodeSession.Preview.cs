using System.IO;
using FFmpeg.AutoGen;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Contracts;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Gpu.D3D11;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Diagnostics;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Runtime;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Session
{
    internal sealed unsafe partial class FfmpegDecodeSession
    {
        private readonly PreviewFrameTimeline previewTimeline;
        private bool usePreviewTimeline, sequentialCursorUsesPreview, previewAtEnd;
        private PreviewNativeFrame? previewPrevious, previewFollowing;
        private long? previewEarlierKeyframe;

        // デコーダーのカーソルは最後に復号した位置を示す。
        // 先のフレームを保持している間も、次に必要な表示位置は YMM4 が決める。
        private DecodedFrameTiming? PreviewCursorTiming => (previewFollowing ?? previewPrevious)?.Timing;

        private bool TrySelectPreviewFrame(long target, bool preferGpu, CancellationToken token,
            Func<DecodedStorageDescriptor, DecodedSourceColorEvidence, bool>? gpuEligible, bool requireGpuRoute,
            out DecodedFrameSelection? frame)
        {
            if (previewFollowing is { } following && previewTimeline.GetStart(following.Timing) <= target)
            {
                previewPrevious?.Dispose();
                previewPrevious = following;
                previewFollowing = null;
            }

            if (previewPrevious is { } previous &&
                (previewFollowing is { } next && previewTimeline.Covers(previous.Timing, next.Timing, target)
                    || previewAtEnd && previewTimeline.GetStart(previous.Timing) <= target))
            {
                frame = TakePrefetchedPreviewFrame(previous, preferGpu, token, gpuEligible)
                    ?? MaterializeFrame(previous.Frame, previous.Timing, previous.Index,
                        preferGpu, token, gpuEligible, requireGpuRoute);
                return true;
            }
            frame = null;
            return false;
        }

        private DecodedFrameSelection? TakePrefetchedPreviewFrame(PreviewNativeFrame previous, bool preferGpu,
            CancellationToken token, Func<DecodedStorageDescriptor, DecodedSourceColorEvidence, bool>? gpuEligible)
        {
            if (!preferGpu || deferredCopyRequest is not { } deferred || gpuEligible is null || sequentialCursorKey is null)
            {
                return null;
            }

            // 表示時刻に対応するフレームは判定済み。準備済みコピーは同じ PTS とインデックスのときだけ採用する。
            using var entry = framePrefetch.TakeExact(previous.Timing, previous.Index, sequentialCursorKey);
            if (entry is null || !gpuEligible(entry.Selection.Storage, entry.Selection.ColorEvidence))
            {
                return null;
            }

            token.ThrowIfCancellationRequested();
            var result = entry.Transfer(deferred.RequestCancellation, deferred.CreationCancellation, deferred.DecoderShutdown);
            Interlocked.Increment(ref framePrefetchAdoptions);
            return result;
        }

        private DrainResult? ObservePreviewFrame(AVFrame* frame, DecodedFrameTiming timing, int index,
            long target, bool preferGpu, CancellationToken token, SelectedFrameOwner selected)
        {
            if (previewPrevious is { } previous && timing.TimelineTicks < previous.Timing.TimelineTicks)
            {
                framePrefetch.Dispose();
                ClearPreviewFrames();
            }

            previewTimeline.Observe(timing);
            var candidate = new PreviewNativeFrame(frame, timing, index);
            if (previewTimeline.GetStart(timing) <= target)
            {
                previewPrevious?.Dispose();
                previewPrevious = candidate;
                return null;
            }

            previewFollowing?.Dispose();
            previewFollowing = candidate;
            if (TrySelectPreviewFrame(target, preferGpu, token, selected.GpuEligible, selected.RequireGpuRoute, out var chosen))
            {
                return new DrainResult(true, false, false, true, chosen, null);
            }

            // デマルチプレクサーの復元位置が要求より先のフレームになる場合がある。
            // FinishSelection で、要求された表示時刻に対して選択結果を検証する。
            var future = MaterializeFrame(frame, timing, index, preferGpu, token, selected.GpuEligible, selected.RequireGpuRoute);
            return new DrainResult(true, false, false, true, future, null);
        }

        private DrainResult FinishPreviewDrain(long target, bool preferGpu, CancellationToken token, SelectedFrameOwner selected)
        {
            previewAtEnd = true;
            var found = TrySelectPreviewFrame(target, preferGpu, token, selected.GpuEligible, selected.RequireGpuRoute, out var frame);
            return new DrainResult(found, true, false, found, frame, null);
        }

        private void ClearPreviewFrames()
        {
            previewPrevious?.Dispose();
            previewFollowing?.Dispose();
            previewPrevious = previewFollowing = null;
            previewAtEnd = false;
            previewEarlierKeyframe = null;
            previewTimeline.Reset();
        }

        private static long? FindEarlierIndexedKeyframe(AVStream* stream, long timestamp)
        {
            var index = ffmpeg.av_index_search_timestamp(stream, timestamp, ffmpeg.AVSEEK_FLAG_BACKWARD);
            if (index < 0)
            {
                return null;
            }

            var current = ffmpeg.avformat_index_get_entry(stream, index);
            if (current is null || current->timestamp == long.MinValue)
            {
                return null;
            }

            var upper = current->timestamp;
            var earlier = ffmpeg.av_index_search_timestamp(stream, upper - 1, ffmpeg.AVSEEK_FLAG_BACKWARD);
            if (earlier < 0 || earlier >= index)
            {
                return null;
            }

            var entry = ffmpeg.avformat_index_get_entry(stream, earlier);
            if (entry is null || entry->timestamp >= upper || entry->timestamp == long.MinValue)
            {
                return null;
            }

            // MP4 の合成時刻オフセットなどにより、シークとインデックスの時刻基準が異なる場合がある。
            // インデックスと同じ時刻にシークするとキーフレーム一つ分だけ早く着くことがあるため、
            // 手前の GOP の内部をシーク先に選ぶ。
            return (long)(entry->timestamp + ((Int128)upper - entry->timestamp) / 2);
        }

        // 復号済みのネイティブフレームは、既存のプール内に最大二枚まで保持する。
        // 要求のキャンセルトークンや公開用の借用は保持しない。
        private sealed class PreviewNativeFrame : IDisposable
        {
            private readonly bool hardware;
            private AVFrame* frame;
            internal DecodedFrameTiming Timing
            {
                get;
            }
            internal int Index
            {
                get;
            }
            internal AVFrame* Frame => frame is null
                ? throw new ObjectDisposedException(nameof(PreviewNativeFrame)) : frame;

            internal PreviewNativeFrame(AVFrame* source, DecodedFrameTiming timing, int index)
            {
                hardware = FfmpegD3D11VaDecoder.IsHardwareFrame(source);
                frame = ffmpeg.av_frame_clone(source);
                if (frame is null)
                {
                    throw new OutOfMemoryException("FFmpeg could not retain an adjacent presentation frame.");
                }

                FfmpegNativeOwnership.FrameAcquired();
                if (hardware)
                {
                    VideoInputResourceInventory.HardwareFrameStarted();
                }

                Timing = timing;
                Index = index;
            }

            public void Dispose()
            {
                var owned = frame;
                if (owned is null)
                {
                    return;
                }

                frame = null;
                ffmpeg.av_frame_free(&owned);
                if (hardware)
                {
                    VideoInputResourceInventory.HardwareFrameStopped();
                }

                FfmpegNativeOwnership.FrameReleased();
            }
        }
    }
}
