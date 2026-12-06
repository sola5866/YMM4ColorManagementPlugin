namespace YMM4ColorManagementPlugin.PluginApi.Frames
{
    /// <summary>確定した変更不可のヘッダーを持つ、一つの所有参照です。Retain は独立した参照を返します。
    /// 破棄時に失敗した場合は、処遇が未確定の所有権を解放または引き渡してから例外を送出します。</summary>
    internal interface IColorFrame : IDisposable
    {
        ColorFrameInfo Info
        {
            get;
        }
        IColorFrame Retain();
    }

    internal interface ITransformOutputLease : IColorFrame
    {
        IFrameUse Use
        {
            get;
        }
        new ITransformOutputLease Retain();
        /// <summary>評価の受付を終了します。GPU 完了の証明と、この参照の所有権の引き取りは行いません。</summary>
        void Abandon(CompletionUnknownReason reason);
    }

    internal interface IRetirementHandoff
    {
        Task CpuClosure
        {
            get;
        }
        Task HandoffCompletion
        {
            get;
        }
        /// <summary>戻る前に生成側の受付とルートの保持を終了します。通常の Dispose を先に呼ぶ必要はありません。</summary>
        void RequestHandoff();
    }

    internal enum CompletionUnknownReason
    {
        CompletionUnknown = 1, DeviceLost, CallbackFault
    }
}
