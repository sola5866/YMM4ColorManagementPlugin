using YMM4ColorManagementPlugin.PluginApi.Frames;
namespace YMM4ColorManagementPlugin.PluginApi.Frames
{
    internal enum FrameUseState
    {
        UpdateOpen, Published, Revoked, Retiring, Retired, Abandoned
    }

    /// <summary>消費側の利用権限です。実装はパイプラインが所有し、GPU 完了の確認とは独立しています。</summary>
    internal interface IFrameUse
    {
        FrameStamp Frame
        {
            get;
        }
        ExecutionContextStamp Context
        {
            get;
        }
        FrameUseState State
        {
            get;
        }
        bool TryBeginRead(FrameStamp exactFrame, ExecutionContextStamp exactContext, out IFrameReadTicket? ticket);
        bool TryHoldUpdate(FrameStamp exactFrame, ExecutionContextStamp exactContext, out IFrameUpdateHold? hold);
    }

    internal interface IFrameReadTicket : IDisposable
    {
        FrameStamp Frame
        {
            get;
        }
        ExecutionContextStamp Context
        {
            get;
        }
    }

    internal interface IFrameUpdateHold : IDisposable
    {
        FrameStamp Frame
        {
            get;
        }
        ExecutionContextStamp Context
        {
            get;
        }
    }

    internal interface IFrameUseOwner : IFrameUse
    {
        // 識別情報の一致だけでなく、この所有者が発行した未終了の読取り許可そのものを要求する。これは CPU 側の受付情報で、
        // ネイティブ資源の有効性と GPU 完了は Rendering が別に確認する。
        bool IsReadTicketOpen(IFrameReadTicket ticket);
        bool IsUpdateHoldOpen(IFrameUpdateHold hold);
        IDisposable Retain();
        void Publish();
        void Revoke();
        void Seal();
        void Abandon(CompletionUnknownReason reason);
    }

    internal interface IFrameUseFactory
    {
        FrameUseAcquisition Create(FrameStamp frame, ExecutionContextStamp context,
            Action notifyConsumerRetired, Action<CompletionUnknownReason> notifyCompletionUnknown,
            IRetirementHandoff producerHandoff);
    }

    /// <summary>パイプラインのファクトリーが初期参照の所有権をトークンとして引き渡します。
    /// 複製した出力は Owner を独立して保持します。このトークンの破棄によって閉じるのはファクトリーの参照だけです。
    /// 所有者の公開・失効処理や、GPU 完了の確認は別に行います。</summary>
    internal sealed class FrameUseAcquisition
    {
        internal FrameUseAcquisition(IFrameUseOwner owner, IDisposable initialReference)
        {
            ArgumentNullException.ThrowIfNull(owner);
            ArgumentNullException.ThrowIfNull(initialReference);
            Owner = owner;
            InitialReference = initialReference;
        }
        internal IFrameUseOwner Owner
        {
            get;
        }
        internal IDisposable InitialReference
        {
            get;
        }
    }

}
