namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.FrameHandoff
{
    internal enum WriterFrameTransferRejectionReason
    {
        DifferentGpu,
        UnknownGpuIdentity,
    }

    /// <summary>例外のメッセージから独立して、受け渡しを拒否した理由を Exception.Data に記録します。</summary>
    internal static class WriterFrameTransferRejection
    {
        private static readonly object ReasonKey = new();

        internal static InvalidDataException Create(WriterFrameTransferRejectionReason reason, string message)
        {
            var error = new InvalidDataException(message);
            error.Data[ReasonKey] = reason;
            return error;
        }

        internal static bool TryGet(Exception error, out WriterFrameTransferRejectionReason reason)
        {
            if (error.Data[ReasonKey] is WriterFrameTransferRejectionReason value)
            {
                reason = value;
                return true;
            }
            reason = default;
            return false;
        }
    }
}
