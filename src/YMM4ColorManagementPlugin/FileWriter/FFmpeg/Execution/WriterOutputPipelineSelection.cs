namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Execution
{
    /// <summary>使用できない GPU 経路を、ジョブが最初のフレームを送る前に拒否します。</summary>
    internal static class WriterOutputPipelineSelection
    {
        internal static void Resolve(bool gpuOutputSupported,
            string? unsupportedStage = null, string? unsupportedReasonCode = null)
        {
            if (unsupportedReasonCode == "unrepresentable-sdr-white")
            {
                throw new NotSupportedException("unrepresentable-sdr-white: The saved Writer white is below the GPU arithmetic capability.");
            }

            if (!gpuOutputSupported)
            {
                throw new NotSupportedException($"{unsupportedReasonCode ?? "gpu-output-plan-unsupported"}: GPU output plan rejected at {unsupportedStage ?? "planning"}.");
            }
        }
    }

    internal enum WriterSessionFailureKind
    {
        CurrentSelection,
        DifferentGpuRejected,
        GpuIdentityUnavailable,
        GpuProcessingFailedNoCpuFallback,
    }

    internal readonly record struct WriterSessionFailureDecision(bool IsCancellation, WriterSessionFailureKind Kind, string? Stage)
    {
        internal static WriterSessionFailureDecision Resolve(Exception? error)
        {
            var rejection = FindTransferRejection(error);
            var kind = rejection switch
            {
                FrameHandoff.WriterFrameTransferRejectionReason.DifferentGpu => WriterSessionFailureKind.DifferentGpuRejected,
                FrameHandoff.WriterFrameTransferRejectionReason.UnknownGpuIdentity => WriterSessionFailureKind.GpuIdentityUnavailable,
                _ when Find<OutputProcessing.Gpu.D3D11.GpuOutputSubmittedException>(error) is not null => WriterSessionFailureKind.GpuProcessingFailedNoCpuFallback,
                _ => WriterSessionFailureKind.CurrentSelection,
            };
            var stage = Find<OutputProcessing.Gpu.D3D11.GpuOutputSubmittedException>(error)?.Stage switch
            {
                OutputProcessing.Gpu.D3D11.GpuOutputFailureStage.ColorTransform => "color-transform",
                OutputProcessing.Gpu.D3D11.GpuOutputFailureStage.Resize => "resize",
                OutputProcessing.Gpu.D3D11.GpuOutputFailureStage.Packing => "packing",
                OutputProcessing.Gpu.D3D11.GpuOutputFailureStage.PackedReadback => "packed-readback",
                OutputProcessing.Gpu.D3D11.GpuOutputFailureStage.PipelineState => "pipeline-state",
                _ => null,
            };
            return new(error is null || Find<OperationCanceledException>(error) is not null, kind, stage);
        }

        private static FrameHandoff.WriterFrameTransferRejectionReason? FindTransferRejection(Exception? error)
        {
            while (error is not null)
            {
                if (FrameHandoff.WriterFrameTransferRejection.TryGet(error, out var reason))
                {
                    return reason;
                }

                if (error is AggregateException aggregate)
                {
                    foreach (var inner in aggregate.InnerExceptions)
                    {
                        if (FindTransferRejection(inner) is { } nested)
                        {
                            return nested;
                        }
                    }
                }
                error = error.InnerException;
            }
            return null;
        }

        private static T? Find<T>(Exception? error) where T : Exception
        {
            while (error is not null)
            {
                if (error is T found)
                {
                    return found;
                }

                if (error is AggregateException aggregate)
                {
                    foreach (var inner in aggregate.InnerExceptions)
                    {
                        if (Find<T>(inner) is { } nested)
                        {
                            return nested;
                        }
                    }
                }
                error = error.InnerException;
            }
            return null;
        }
    }

    internal sealed class WriterSessionTerminalException(Exception? primary, Exception cleanup)
        : AggregateException("Writer failed and terminal cleanup did not complete normally.",
            primary is null ? [cleanup] : [primary, cleanup])
    {
        internal Exception? PrimaryFailure { get; } = primary;
        internal Exception CleanupFailure { get; } = cleanup;
    }

    internal sealed class WriterDeferredCleanupTimeoutException(TimeSpan timeout)
        : TimeoutException($"Writer deferred cleanup did not reach a terminal result within {timeout}.")
    {
        internal TimeSpan Timeout { get; } = timeout;
    }
}
