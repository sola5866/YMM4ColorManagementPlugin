namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.OutputProcessing.Gpu.D3D11
{
    /// <summary>製品アセンブリの後片付け試験でのみ、失敗を注入するために使います。</summary>
    internal static class GpuOutputConstructionTestHooks
    {
        private sealed record State(string FailureStage, Action<string> ObserveDisposed, string? NativeReturnFailure);
        private static readonly AsyncLocal<State?> Current = new();

        internal static IDisposable Configure(string failureStage, Action<string> observeDisposed, string? nativeReturnFailure = null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(failureStage);
            ArgumentNullException.ThrowIfNull(observeDisposed);
            if (Current.Value is not null)
            {
                throw new InvalidOperationException("GPU output construction test hooks are already configured on this execution context.");
            }

            Current.Value = new(failureStage, observeDisposed, nativeReturnFailure);
            return new Scope();
        }

        internal static void Inject(string stage)
        {
            if (string.Equals(Current.Value?.FailureStage, stage, StringComparison.Ordinal))
            {
                throw new GpuOutputConstructionException(stage);
            }
        }

        internal static void ObserveDisposed(string owner) => Current.Value?.ObserveDisposed(owner);
        internal static void DisposeNative(IDisposable? resource, string owner)
        {
            if (resource is null)
            {
                return;
            }

            if (Current.Value?.NativeReturnFailure == owner)
            {
                throw new IOException("injected-live-native-return-failure:" + owner);
            }

            resource.Dispose();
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

    internal sealed class GpuOutputConstructionException(string stage) : IOException("Injected GPU output construction failure at " + stage)
    {
        internal string Stage { get; } = stage;
    }

    internal sealed class GpuOutputResourceCleanupException(string message, params Exception[] errors) : AggregateException(message, errors);
}
