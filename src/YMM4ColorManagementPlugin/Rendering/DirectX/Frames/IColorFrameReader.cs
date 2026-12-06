using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.Rendering.DirectX
{
    /// <summary>選択された標準ソースから、読込みまたは更新が済んだ画像を取得します。</summary>
    public interface IColorFrameReader : IDisposable
    {
        ColorResult<FrameLease> TryAcquireUpdated(ColorUpdateId? expected = null);
    }
}
