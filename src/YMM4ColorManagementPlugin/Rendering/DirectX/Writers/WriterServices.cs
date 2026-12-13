using Vortice.Direct3D11;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.FileWriter;
using YukkuriMovieMaker.Plugin.FileWriter;
using YukkuriMovieMaker.Project;

namespace YMM4ColorManagementPlugin.Rendering.DirectX
{
    /// <summary>設定画面の生成中に、対象プロジェクト専用の読み取り関数を取得する任意のホスト機能です。</summary>
    public interface IProjectOutputReader
    {
        /// <summary>GetVideoConfigView に渡されたインスタンスを指定します。返された関数は画面のスレッドで
        /// 現在の設定を読みます。画面の終了やプロジェクトの交代後は値を返しません。</summary>
        ColorResult<Func<ColorResult<ProjectOutputIntent>>> BindProjectOutput(IVideoFileWriterPlugin plugin, VideoInfo info);
    }

    /// <summary>乗算済み FP32 RGB を黒背景に合成し、記録用の不透明な FP32 RGB に変換する任意のホスト機能です。</summary>
    public interface IColorTextureTransforms
    {
        /// <summary>固定寸法の処理器を生成します。出力は D65 の BT.709 / BT.2020 γ2.4、sRGB、BT.2100 PQ、
        /// または BT.2100 HLG (1000 nit、γ1.2) です。トーンは RGB クリップか Mobius、色域は RGB クリップか
        /// 輝度保持圧縮を指定します。未対応の色や方式は代替せず例外を返します。</summary>
        IColorTextureTransform Prepare(ID3D11Device device, int width, int height, ColorSpace input,
            ColorSpace output, ColorMapping mapping, double sdrWhiteNits, double targetPeakNits);
    }

    /// <summary>ワーカーからも使える D3D11 変換です。呼び出し元が処理器と即時コンテキストを直列化し、
    /// デバイス失効後は再使用しません。結果は次の書き込みまたは破棄までの借用です。</summary>
    public interface IColorTextureTransform : IDisposable
    {
        ID3D11Texture2D EncodedTexture { get; }
        ID3D11ShaderResourceView EncodedView { get; }

        /// <summary>同一デバイスの即時コンテキストと単一面・単一ミップ・非 MSAA の R32G32B32A32_FLOAT
        /// SRV を指定します。最初の GPU 操作の前に submitted を true にします。入力と結果の最終使用が
        /// 完了するまで資源を保持し、再利用と破棄の前に GPU 完了を確認してください。</summary>
        void Dispatch(ID3D11DeviceContext context, ID3D11ShaderResourceView source, ref bool submitted);

        /// <summary>完了不明時は入力と関連資源を隔離し、このメソッドを呼んでから Dispose します。
        /// Writer の借用中なら同じコールバックから例外を返してください。</summary>
        void IsolateMemory();
    }
}
