using System.Diagnostics.CodeAnalysis;

namespace YMM4ColorManagementPlugin.PluginApi
{
    /// <summary>接続または処理の結果です。</summary>
    public enum ColorStatus
    {
        NotReady = 0,
        Success,
        Unavailable,
        AmbiguousHost,
        Stopped,
        Unsupported,
        NoOutput,
        NotUpdated,
        StaleUpdate,
        WrongSource,
        WrongDevice,
        WrongThread,
        UnknownColor,
        MissingConditions,
        InvalidPixels,
        Busy,
        ResourceLimit,
        Cancelled,
        TimedOut,
        DeviceLost,
        Failed,
    }

    /// <summary>成功時に結果を保持します。既定値は準備前の状態を表します。</summary>
    public readonly struct ColorResult<T>
    {
        private readonly T? value;

        private ColorResult(ColorStatus status, T? value, string? detail)
        {
            Status = status;
            this.value = value;
            Detail = detail;
        }

        public ColorStatus Status { get; }

        public string? Detail { get; }

        public static ColorResult<T> Ok(T value)
        {
            ArgumentNullException.ThrowIfNull(value);
            return new(ColorStatus.Success, value, null);
        }

        public static ColorResult<T> FromStatus(ColorStatus status, string? detail = null)
        {
            if (!Enum.IsDefined(status) || status == ColorStatus.Success)
            {
                throw new ArgumentOutOfRangeException(nameof(status));
            }

            return new(status, default, detail);
        }

        public bool TryGet([MaybeNullWhen(false)] out T value)
        {
            if (Status == ColorStatus.Success)
            {
                value = this.value!;
                return true;
            }

            value = default;
            return false;
        }
    }

    /// <summary>ソースと、そのソースが発行した更新を識別します。</summary>
    public readonly record struct ColorUpdateId(ulong SourceId, ulong Revision);
}
