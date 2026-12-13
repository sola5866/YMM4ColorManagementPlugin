# 生成画像に色情報を付ける

標準プラグインの作者は、YMM4 が取得する画像に対応した色情報を発行できます。ブラシや場面切り替えでは、親の描画色も受け取れます。

## 生成画像と描画色の通知

| 対象プラグイン | 使う公開契約 | 標準更新で行うこと |
| --- | --- | --- |
| 図形・立ち絵・外部文字 | `IColorGeneratedSource.ColorOutputs` | 標準の `Output`、または外部文字の `Outputs` に含まれる標準画像を `ColorImageInfo` とともに `GeneratedColorOutput` で発行する。画像と情報を次の変更開始まで有効に保つ。 |
| 動画・静止画のファイルソース | `IColorImageOutput.OutputColor` | 動画の標準 `Update` や静止画の `CreateBitmap` で、標準画像と同じ画素に対応する `ColorOutputInfo` を発行する。 |
| ブラシ | `IColorBrushSource.SetDrawingColorSpace` | 親の描画色を受け取り、ブラシが使う色や素材をそろえる。 |
| 場面切り替え | `IColorTransitionSource.SetWorkingColorSpace` | 枝の色をそろえた親の作業色を標準更新前に受け取る。 |

ファイル素材を画像ブラシへ接続するときは、標準ソースを更新してから `session.UseBrushInput(output, bind)` を呼びます。`bind` では借用画像、またはその画像で更新した変換ノードの出力をブラシにつなぎます。正常に接続すると、ホストは親の描画に必要な依存を保持します。親が管理する更新の外や、入力の依存を安全に保持できない場合は `Unsupported` が返ります。

### 実装例

画像を生成した更新では、数値 RGB の色定義と乗算済みまたは不透明のアルファを指定して 1 件発行します。全面が透明な画像も 1 件です。描画なしを報告する更新では `ColorOutputs` を空にし、標準 `Output` が必要な場合は有効な空画像も返します。次のソースは、受け取った乗算済み FP32 ビットマップを所有して発行します。

```csharp
using System.Collections.Generic;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Plugin.Shape;
using ColorSpace = YMM4ColorManagementPlugin.PluginApi.ColorSpace;

public sealed class MyShapeSource(ID2D1Bitmap1 bitmap) : IShapeSource, IColorGeneratedSource
{
    private static readonly ColorImageInfo ImageInfo = new(
        new RgbFrameColor(ColorSpace.Rgb(RgbGamut.Srgb, TransferFunction.Linear, LuminanceDefinition.RelativeWhite)),
        ColorOrigin.Known, AlphaMode.Premultiplied, DrawPrecision.Float32);

    public ID2D1Image Output => bitmap;
    public IReadOnlyList<GeneratedColorOutput> ColorOutputs { get; private set; } = [];

    public void Update(TimelineItemSourceDescription description)
    {
        ColorOutputs = [new(Output, ImageInfo)];
    }

    public void Dispose()
    {
        ColorOutputs = [];
        bitmap.Dispose();
    }
}
```

## 関連ソース

- [生成ソースの公開型](../../../src/YMM4ColorManagementPlugin/Rendering/DirectX/Frames/IColorGeneratedSource.cs)
- [ブラシとトランジションの公開型](../../../src/YMM4ColorManagementPlugin/Rendering/DirectX/Frames/IColorSceneSources.cs)
- [静止画・動画を読む](frame-access.md#静止画動画を読む)
