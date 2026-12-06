using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.ColorPipeline.Frames.Use
{
    /// <summary>ソースの描画要求内で利用側ファクトリーの試行結果を所有します。
    /// 取得に失敗した端点から元の借用の終了は判断できません。引き渡しはソースの CPU 処理終了後に開始します。</summary>
    internal sealed class FrameDrawAttachment
    {
        internal IFrameDrawRetirement? Endpoint
        {
            get; private set;
        }
        internal Exception? Failure
        {
            get; private set;
        }
        internal bool Validated
        {
            get; private set;
        }
        internal bool Started
        {
            get; private set;
        }
        private bool armed, released;
        internal void Start() => Started = true;
        internal void Own(IFrameDrawRetirement endpoint) => Endpoint = endpoint;
        internal void Validate() => Validated = true;
        internal void Fail(Exception failure) => Failure = Failure is null ? failure : new AggregateException(Failure, failure);
        internal CompositeFrameStatus Enqueue(ExecutionContextStamp context)
        {
            if (!Validated || Failure is not null || released)
            {
                return CompositeFrameStatus.Unavailable;
            }

            if (armed)
            {
                return CompositeFrameStatus.Success;
            }

            var status = Endpoint!.EnqueueCompletionMarker(context);
            if (status == CompositeFrameStatus.Success)
            {
                armed = true;
            }

            return status;
        }
        internal CompositeFrameStatus Poll(ExecutionContextStamp context)
        {
            if (!armed || !Validated || Failure is not null)
            {
                return CompositeFrameStatus.Unavailable;
            }

            return Endpoint!.ReportCompleted(context);
        }
        internal void ReleaseProven()
        {
            if (released)
            {
                return;
            }

            Endpoint!.Dispose();
            released = true;
        }
        internal async Task CloseUnknownAsync()
        {
            if (released)
            {
                return;
            }

            if (!Validated && Failure is { } cause)
            {
                try
                {
                    Endpoint?.RequestHandoff();
                }
                catch (Exception handoff) { throw new AggregateException(cause, handoff); }
                throw new InvalidOperationException("Draw attempt has no safe matching endpoint proof; ownership retained.", cause);
            }
            var endpoint = Endpoint ?? throw new InvalidOperationException("Missing owned draw endpoint.");
            if (!Validated)
            {
                throw new InvalidOperationException("Draw attempt did not finish validation.");
            }

            endpoint.RequestHandoff();
            await endpoint.CpuClosure.ConfigureAwait(false);
            await endpoint.HandoffCompletion.ConfigureAwait(false);
            endpoint.Dispose();
        }
    }
}
