# フレームの取得と借用

`IColorGraphicsSession.Attach` で YMM4 の標準ソースに接続し、`IColorSourceOutput.UseOutput` で更新済みの画像を読み取ります。コールバックが受け取る `ColorGraphView` に、Direct2D の `Image` と、同じ更新の `Info` がそろいます。`Info.ImageInfo` は色定義・由来・アルファ・精度を、`Info.UpdateId` は出力したソースと更新を表します。

## 静止画・動画を読む

| 対象 | 接続と取得 |
| --- | --- |
| 静止画 | YMM4 の `ImageFileSourceFactory` が読み込んだ `IImageFileSource` を `Attach` に渡します。ソースの `Output` が差し替わったら接続し直します。対応する同梱 WIC の原画は、ICC 付きなら線形 BT.2020、ICC なしなら sRGB の `RgbFrameColor` として借りられます。読取り中の画素と色は `UseOutput` で確認します。 |
| 動画 | YMM4 の `VideoFileSourceFactory` が選んだ `IVideoFileSource` を `Attach` に渡します。ソースを自分で更新する場合は、標準の `Update` を一度呼んでから `UseOutput` で読み取ります。 |

`SourceReadRequest` を省略すると利用できるソース表現を取得します。拡張符号値の保持に FP32 が必要な場合は `new SourceReadRequest(SourcePrecision.Rgba32Float)` を指定します。FP32 を供給できないソースでは `Unsupported` が返るので、処理に必要な精度に合わせて扱います。

```csharp
using System;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.Rendering.DirectX;
using YukkuriMovieMaker.Plugin.FileSource;

public static class VideoOutputExample
{
    public static ColorStatus ReadAt(IColorGraphicsSession session, IVideoFileSource video,
        TimeSpan time, ColorOutputAction read)
    {
        var result = session.Attach(video, new(SourcePrecision.Rgba32Float));
        if (!result.TryGet(out var output))
        {
            return result.Status;
        }

        using (output)
        {
            video.Update(time);
            return output.UseOutput(read);
        }
    }
}
```

繰り返し読む場合は接続を保持し、利用を終えたら破棄します。標準ソースの所有権は呼び出し側または YMM4 にあります。

ファイルソースの作者は `IColorImageOutput` で、標準ファクトリーが返した実際の画像の色を発行できます。静止画では `CreateBitmap` の戻り値に対応する色を、動画では成功した `Update` の `Output` に対応する色を設定します。描く画像がない更新には `ColorOutputInfo.Empty` を使います。

YMM4 4.58 の標準タイムライン用の動画ソースは、生成時から有効な `Output` を持ち、同じ出力画像に各更新の画素を反映します。タイムラインは生成時の画像を保持して描画します。公開 `Attach` で直接読む場合は、各更新後にその時点の `Output` を借ります。

## 動画と静止画を発行する

標準ファクトリーが選んだプラグインに、次の任意契約を実装します。中核のない環境では YMM4 が標準の `CreateVideoFileSource` または `CreateBitmap` を呼びます。

### 量子化前の動画フレーム

1. [IVideoColorInputPlugin](../../../src/YMM4ColorManagementPlugin/Rendering/DirectX/FileSources/VideoColorInput.cs) の `OpenVideo` で `IVideoColorSource` を返します。`SourceSignal` には素材の色を記述します。
2. `ReadFrame` は [VideoFrameRequest](../../../src/YMM4ColorManagementPlugin/PluginApi/FileSource/VideoFrameRequest.cs) の指定と素材情報から実効色を決めます。次の要求が同じ時刻でも、受け取った要求そのものを `VideoRgbFrame` に添えてください。画像は同じデバイス上の 96 DPI の乗算済み RGBA FP32 です。
3. 標準出力を使う場合は `ObserveUpdate` で次の `Update` を観測します。同じ更新から一度だけ量子化前の画像を渡します。空のときは明示的に `null` を渡し、読取り側には `NoOutput` が返ります。発行自体を忘れた場合は失敗です。

渡した画像は保持参照を含めて返却されるまで書き換えません。`Abandon` を受けた面は再利用できません。ソースの終了時には `Completion` で後片付けの完了を通知します。

### 静止画の原画

YMM4 標準 WIC が先に選ばれたときにも原画を提供する場合は、`IOriginalImageFileSource` を継承する `IStandardWicOriginalImageSource` を実装します。標準 WIC のビットマップと同じフレーム、向き、寸法、アルファを保証できる画像だけを受け付けます。ホストが優先順に問い合わせ、全員が `false` を返した場合は標準ビットマップを使います。通常の `IOriginalImageFileSource` には、その入力自身が選ばれたときだけ問い合わせます。`false` を返した場合はそのプラグイン自身の標準 `CreateBitmap` が呼ばれ、YMM4 標準 WIC へ委譲する場合は `OriginalImageRequiresStandardDecoderException` を送出します。

`IOriginalImageFileSource.TryAcquireOriginalImage` は一回の取得に固有の ID と [原画の記述と標本](../../../src/YMM4ColorManagementPlugin/PluginApi/FileSource/OriginalImageInputContracts.cs)を返します。標本は 8 または 16 ビットの元データを 0～65535 に展開し、RGBA または CMYK の順に格納します。CMYK の K とアルファは別々に渡します。ICC は元のバイト列を、ICC のない sRGB 素材には `OriginalImageSourceColor.AssumedSrgb` を指定します。

借用した標本は中核が複製し、`IOriginalImageLease.Dispose` で返却します。配列を譲渡できる場合は `request.TransferOwnership` で複製を省けます。中核はどちらの場合も原画を検証し、同じ取得から標準画像と管理用の画像を作成します。

タイムライン上では、同梱 WIC が取得した RGB 原画の符号値と ICC を対応エフェクトへ渡します。ファイルソースを直接借用する場合は、原画から準備した数値 RGB の画像を受け取ります。標準 WIC に委譲した画像は標準出力として扱い、FP32 を必須にした原画の要求には `Unsupported` が返ります。

## タイムラインを読む

YMM4 が生成した `ITimelineSource` には、読みたい色を指定して最初の標準 `Update` より前に接続します。更新が完了してから `UseOutput` を呼びます。

- `session.Attach(timeline, TimelineRgbSpace.Timeline)` は合成に使う作業色のグラフを借ります。
- `session.Attach(timeline, TimelineRgbSpace.ProjectOutput)` はプロジェクト出力色に変換した同じ更新のグラフを借ります。

### 更新 ID の照合と再取得

`UseOutput(action, expected)` に期待する `ColorUpdateId` を渡せます。再生停止中は同じ更新を借り直せます。同じ時刻を更新し直すと別の ID になります。

### CPU から画素を読み取る（`RenderBitmap`）

`UseOutput` の中で `session.RenderBitmap(frame, options)` を呼びます。たとえば、下の例は乗算済み FP32 の RGBA を透明背景で読み戻します。DPI を省略すると 96 DPI で出力します。無限範囲の画像では `ColorSurfaceOptions.Bounds` に有限の DIP 範囲を指定します。

```csharp
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX;

public static class BitmapReadExample
{
    public static ColorStatus Copy(IColorGraphicsSession session, IColorSourceOutput output,
        byte[] destination, int strideBytes)
    {
        var options = new ColorBitmapOptions(new(PixelFormat.Rgba32Float, AlphaMode.Premultiplied));
        return output.UseOutput(frame =>
        {
            var result = session.RenderBitmap(frame, options);
            if (!result.TryGet(out var bitmap))
            {
                return result.Status;
            }

            using (bitmap)
            {
                // bitmap.Description の Width と Height が物理画素数を示します。
                return bitmap.CopyPixels(destination, strideBytes);
            }
        });
    }
}
```

`RenderBitmap` が返したビットマップは呼び出し側が所有します。GPU 上で更新をまたいで画素を使う場合は `Materialize` で独立した `ColorSurface` を作り、`UseGraph` で同じセッションに接続します。

## プレビューターゲットへ描く

借りた画像は、同じセッションの `RunDraw(target, frame, action)` で描きます。`ColorDrawOptions.ImageToTarget` の変形は画像の描画中だけ適用されます。編集オーバーレイも同じバッチで描けます。 [外部プレビューのコード例](preview.md#描画の手順)

## 関連ドキュメント・ソース

- [フレームの契約](../reference/frame-contract.md)
- [色と画素の契約](../reference/color-and-pixel-contract.md)
- [描画セッション](../../../src/YMM4ColorManagementPlugin/Rendering/DirectX/IColorGraphicsSession.cs)
- [出力の借用](../../../src/YMM4ColorManagementPlugin/Rendering/DirectX/IColorSourceOutput.cs)
