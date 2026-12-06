using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.Preview;
using YukkuriMovieMaker.Commons;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Adapters
{
    /// <summary>選択された表示所有者が Commit 中に共有 Draw へ接続する任意機能です。</summary>
    internal interface IColorManagedPreviewDrawHost
    {
        IColorManagedPreviewDrawRegistration AttachDraw(PreviewOwnerActivation activation,
            Func<PreviewDrawContext, PreviewDrawSubmission?> prepare);
    }

    internal interface IColorManagedPreviewDrawRegistration
    {
        void RequestRefresh();
        Task Close();
    }

    /// <summary>共有 Draw 内でだけ使えるフレーム、合成取得と描画コンテキストです。</summary>
    internal sealed record PreviewDrawContext(HostObjectId Source, CompositeFrameInfo Frame,
        ICompositeFramePresenter Presenter, IGraphicsDevicesAndContext Devices);

    /// <summary>一回の Draw に渡す変換済み画像です。Return は Draw 完了なら true、中止なら false で一度呼ばれます。
    /// Return で必要な GPU 完了を確認し、確認できない資源を隔離するのは画像の所有者です。</summary>
    internal sealed record PreviewDrawSubmission(ID2D1Image Image, Action<bool> Return);
}
