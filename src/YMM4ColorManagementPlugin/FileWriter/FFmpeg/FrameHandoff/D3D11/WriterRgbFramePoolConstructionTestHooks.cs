namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.FrameHandoff.D3D11
{
    /// <summary>製品アセンブリのプール構築試験でのみ、失敗を注入するために使います。</summary>
    internal static class WriterRgbFramePoolConstructionTestHooks
    {
        private sealed record State(string FailureStage, Func<string, Exception> CreateFailure, Action<string> ObserveDisposed, string? CleanupFailureOwner);
        private static readonly AsyncLocal<State?> Current = new();

        internal static IDisposable Configure(string failureStage, Func<string, Exception> createFailure,
            Action<string> observeDisposed, string? cleanupFailureOwner = null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(failureStage);
            ArgumentNullException.ThrowIfNull(createFailure);
            ArgumentNullException.ThrowIfNull(observeDisposed);
            if (Current.Value is not null)
            {
                throw new InvalidOperationException("GPU handoff pool construction hooks are already configured.");
            }

            Current.Value = new(failureStage, createFailure, observeDisposed, cleanupFailureOwner);
            return new Scope();
        }

        internal static void Inject(string stage)
        {
            var state = Current.Value;
            if (string.Equals(state?.FailureStage, stage, StringComparison.Ordinal))
            {
                throw state!.CreateFailure(stage);
            }
        }

        internal static void ObserveDisposed(string owner)
        {
            var state = Current.Value;
            state?.ObserveDisposed(owner);
            if (string.Equals(state?.CleanupFailureOwner, owner, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("injected-pool-cleanup-failure:" + owner);
            }
        }

        private sealed class Scope : IDisposable
        {
            private int disposed;
            public void Dispose()
            {
                if (Interlocked.Exchange(ref disposed, 1) == 0)
                {
                    Current.Value = null;
                }
            }
        }
    }
}
