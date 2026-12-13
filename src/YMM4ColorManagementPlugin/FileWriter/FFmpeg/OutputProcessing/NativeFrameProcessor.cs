using YMM4ColorManagementPlugin.Rendering.DirectX;
using Vortice.Direct3D11;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.OutputProcessing
{
    /// <summary>借用した入力から P010 面へ直接書き込み、完了を確認してから NVENC に渡します。</summary>
    internal sealed class NativeFrameProcessor : IDisposable
    {
        private readonly WriterRgbFramePool pool;
        private readonly NativeVideoOutput output;
        private readonly GpuColorTransformStage color;
        private GpuOutputTimer? timer;
        private bool isolated;

        internal NativeFrameProcessor(WriterRgbFramePool pool, NativeVideoOutput output, ResolvedOutputImagePlan plan,
            Func<ID3D11Device, int, int, IColorTextureTransform> colorFactory)
        {
            if (plan.RequiresResize)
            {
                throw new NotSupportedException("Direct encoding requires matching input and output dimensions.");
            }

            this.pool = pool;
            this.output = output;
            color = new(pool.Device, plan.SourceWidth, plan.SourceHeight, colorFactory);
        }

        internal void Encode(WriterRgbFramePool.Frame frame, long repeat, IWriterPipelineStageObserver? timing,
            CancellationToken token)
        {
            for (long i = 0; i < repeat; i++)
            {
                output.Acquire(token);
                SubmitAndWait(frame, output.Frames, timing);
                token.ThrowIfCancellationRequested();
                using var send = timing?.Measure(WriterStage.NativeSend);
                output.Send(token);
            }
        }

        private void SubmitAndWait(WriterRgbFramePool.Frame frame, long sequence, IWriterPipelineStageObserver? timing)
        {
            bool submitted = false;
            if (timing?.MeasureGpuTime == true)
            {
                timer ??= new();
            }

            try
            {
                pool.Submit(frame, timing, (context, source, _) =>
                {
                    timer?.Begin(pool.Device, context);
                    try
                    {
                        using (timing?.Measure(WriterStage.Color))
                        {
                            color.Dispatch(context, source, ref submitted);
                        }

                        using var packing = timing?.Measure(WriterStage.PackSubmit);
                        output.Dispatch(context, color.EncodedView, sequence, timer);
                    }
                    finally
                    {
                        timer?.End(context);
                    }
                });
                using (timing?.Measure(WriterStage.NativeWait))
                {
                    output.WaitForPacking();
                }
            }
            catch
            {
                if (submitted || output.Pending)
                {
                    isolated = true;
                    try { frame.Quarantine(); }
                    finally
                    {
                        try { timer?.IsolateNative(); }
                        finally { color.IsolateMemory(); }
                    }
                }

                throw;
            }

            if (timer is not null && pool.Completions.ReadMilliseconds(timer) is { } duration)
            {
                timing?.Measure(WriterStage.PackGpu, gpuMilliseconds: duration).Dispose();
            }
        }

        public void Dispose()
        {
            if (!isolated)
            {
                timer?.Dispose();
            }

            // 隔離した変換器も Dispose で COM 参照を隔離先へ移す。
            color.Dispose();
        }
    }
}
