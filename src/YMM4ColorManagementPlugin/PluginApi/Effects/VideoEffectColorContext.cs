using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.Frames;

namespace YMM4ColorManagementPlugin.PluginApi.Effects
{
    internal interface IIccColorFrameParticipant
    {
    }

    internal interface IColorManagedVideoEffectProcessor
    {
        IVideoEffectColorUpdate BeginUpdate(VideoEffectColorContext context, IVideoEffectColorFrames frames);
        Task Completion
        {
            get;
        }
    }

    // 同一のネイティブ画像は接続したまま使う。画素と色の更新は毎回の Update とそのスコープで受け取る。
    internal interface IStableColorManagedEffectInput
    {
    }

    internal interface IVideoEffectColorUpdate : IDisposable
    {
        VideoEffectOutput TakeOutput();
    }

    /// <summary>ホストが発行した一回分のネイティブ Update です。所有するスコープが終わるまで Input を借用します。</summary>
    internal sealed class VideoEffectColorContext
    {
        private readonly IManagedEffectTransaction transaction;
        private int active = 1;

        internal VideoEffectColorContext(IManagedEffectTransaction transaction, ProjectColorContext projectColor)
        {
            ArgumentNullException.ThrowIfNull(transaction);
            ArgumentNullException.ThrowIfNull(projectColor);
            if (!transaction.DrawResult.IsValid || transaction.Input.Info.ColorOrNull is null)
            {
                throw new ArgumentException("effect-color-context-input-or-update-unavailable");
            }

            this.transaction = transaction;
            ProjectColor = projectColor;
            UpdateId = transaction.DrawResult;
            RequireCurrent();
        }

        public HostDrawResultId UpdateId
        {
            get;
        }
        public FrameStamp Frame => transaction.Frame;
        public ExecutionContextStamp Context => transaction.Context;
        public EffectExecutionStamp Effect => transaction.Effect;
        public IColorFrame Input
        {
            get
            {
                RequireCurrent();
                return transaction.Input;
            }
        }
        public EffectColorState ColorState => transaction.CurrentColorState;
        public ProjectColorContext ProjectColor
        {
            get;
        }
        public IColorDefinitionView Definitions => transaction.Definitions;
        public CancellationToken CancellationToken => transaction.Cancellation;
        public bool IsCurrent => Volatile.Read(ref active) != 0 && !CancellationToken.IsCancellationRequested && transaction.IsCurrent;

        internal IManagedEffectTransaction Transaction
        {
            get
            {
                RequireCurrent();
                return transaction;
            }
        }
        internal void RequireCurrent()
        {
            CancellationToken.ThrowIfCancellationRequested();
            if (!IsCurrent)
            {
                throw new InvalidOperationException("effect-color-context-ended-or-stale");
            }
        }
        internal void Close() => Interlocked.Exchange(ref active, 0);
    }
}
