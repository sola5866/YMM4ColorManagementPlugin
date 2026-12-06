using YMM4ColorManagementPlugin.PluginApi;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YukkuriMovieMaker.Player.Video;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Adapters
{
    /// <summary>標準の Update が完了したタイムラインソースを借りる任意機能です。</summary>
    internal interface IColorManagedUpdatedTimelineReads
    {
        /// <summary>
        /// 現在の発行をソースとコンテキストで照合します。expected があれば更新識別子も一致する必要があります。
        /// Update は呼びません。取得したスレッドで描画を提出し、次の更新より先に借用を返します。
        /// </summary>
        CompositeFrameStatus TryAcquireUpdated(ITimelineSource source, ID2D1DeviceContext context,
            out IUpdatedTimelineRgbRead? read, TimelineRgbSpace space = TimelineRgbSpace.Timeline, FrameStamp? expected = null);
    }


    /// <summary>画像を同じスレッド・コンテキストの描画に使い、対応する GPU 完了を通知する借用です。</summary>
    internal interface IUpdatedTimelineRgbDrawRead : IUpdatedTimelineRgbRead
    {
        /// <summary>EndDraw が成功した後に呼びます。Busy の間は再度呼べます。初回呼び出し後は画像を使用できません。</summary>
        CompositeFrameStatus CompleteDraw();

        /// <summary>EndDraw に失敗したか完了を確認できない描画を中止し、使用中の資源を隔離します。</summary>
        void AbortDraw();
    }

    internal interface IUpdatedTimelineRgbRead : IGpuRgbRead
    {
        /// <summary>借用した画像の実際の色、アルファ、範囲、記憶形式と更新識別子です。</summary>
        ColorFrameInfo Info
        {
            get;
        }
    }
}
