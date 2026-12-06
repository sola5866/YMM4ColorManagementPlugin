using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Plugin;
using YukkuriMovieMaker.Plugin.FileSource;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Adapters
{
    /// <summary>標準ファクトリーで選択したファイルソースの、色記述付き RGB を読み取ります。</summary>
    internal interface IColorManagedFileSourceReads
    {
        bool TryAttachImage(IImageFileSource source, IGraphicsDevicesAndContext devices, out IColorManagedImageFileReader? reader);
        bool TryAttachVideo(IVideoFileSource source, out IColorManagedVideoFileReader? reader);
    }

    /// <summary>ファイル素材用の標準ファクトリーと、選択されたソースの RGB 読取りを提供します。</summary>
    internal interface IColorManagedFileSourceAccess : IColorManagedFileSourceReads
    {
        /// <summary>素材用途で YMM4 が選んだ動画ソースを返します。呼び出し側が所有します。</summary>
        IVideoFileSource? CreateVideo(IGraphicsDevices devices, string path);
    }

    /// <summary>呼び出し側は標準ソースより先にリーダーを解放します。</summary>
    internal interface IColorManagedImageFileReader : IDisposable
    {
        /// <summary>同じ読込みの画素と色を返します。同じスレッドで借用を返します。</summary>
        IGpuRgbRead Acquire();
    }

    /// <summary>呼び出し側は標準ソースより先にリーダーを解放します。</summary>
    internal interface IColorManagedVideoFileReader : IDisposable
    {
        /// <summary>標準の Update を一回呼び、その時刻の画素と色を返します。</summary>
        /// <returns>指定時刻の表現に未対応の場合は null です。取得の失敗は例外で通知します。</returns>
        IGpuRgbRead? UpdateAndAcquire(TimeSpan sourceTime);
    }

    /// <summary>標準画像ファクトリーが実際に選択した画像プラグインの任意契約です。</summary>
    internal interface IColorManagedImageFileRgbSource
    {
        /// <summary>作成済み標準ビットマップと同じ読込みに接続します。未対応の画像では null を返します。</summary>
        IColorManagedImageFileReader? AttachRgbRead(ID2D1Bitmap standard, IGraphicsDevicesAndContext devices);
    }

    /// <summary>標準動画ファクトリーが実際に選択した動画ソースの任意契約です。</summary>
    internal interface IColorManagedVideoFileRgbSource
    {
        IColorManagedVideoFileRgbPublisher? AttachRgbRead();
    }

    /// <summary>動画プラグインを変更せずに、標準ファクトリーが選択したソースに接続する任意アダプターです。</summary>
    internal interface IColorManagedVideoFileRgbAdapter<TPlugin> : IPlugin where TPlugin : class, IVideoFileSourcePlugin
    {
        IColorManagedVideoFileRgbPublisher? AttachRgbRead(TPlugin plugin, IVideoFileSource source, IGraphicsDevicesAndContext devices);
    }

    /// <summary>選択した動画ソースの次の標準 Update を観測します。</summary>
    internal interface IColorManagedVideoFileRgbPublisher : IDisposable
    {
        IColorManagedVideoFileRgbUpdate BeginUpdate(TimeSpan sourceTime);
        IColorManagedVideoFileRgbUpdate? BeginColorUpdate(TimeSpan sourceTime) => null;
    }

    /// <summary>各更新の成功結果を一度だけ渡します。</summary>
    internal interface IColorManagedVideoFileRgbUpdate : IDisposable
    {
        /// <summary>Update が成功した後に呼びます。未発行または時刻不一致は例外にします。</summary>
        /// <returns>今回の表現が非対応の場合だけ null を返します。</returns>
        IGpuRgbRead? Acquire();
    }

    /// <summary>配置済みの不変ビットマップを、別の描画の完了まで保持できる読取りです。</summary>
    internal interface IRetainableFileRgbRead : IGpuRgbRead
    {
        IRetainedFileRgbBitmap RetainBitmap();
        ColorOrigin Origin => ColorOrigin.Known;
    }

    /// <summary>更新とは独立した画像の保持です。返却は GPU 完了を確認した所有者が別スレッドから行えます。</summary>
    internal interface IRetainedFileRgbBitmap : IDisposable
    {
        ID2D1Bitmap1 Bitmap
        {
            get;
        }
        /// <summary>GPU 完了が不明な場合に画像を隔離し、この保持を終了します。</summary>
        void Abandon();
    }
}
