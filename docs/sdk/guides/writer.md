# カラーマネジメント対応 Writer を作る

YMM4 の標準 `CreateVideoFileWriter` から `IColorVideoFileWriter` を実装した Writer を返すと、選択した色空間の乗算済み FP32 映像とメタデータを受け取れます。

## 書き出しの入力色を選ぶ

`VideoInput` に、合成用の作業色で受け取る `TimelineRgbSpace.Timeline`、または納品用の出力色で受け取る `TimelineRgbSpace.ProjectOutput` を指定します。

ホストは書き出し開始時に `PrepareColor` で実際の入力色とプロジェクトの出力意図を通知します。ファイルに記録する色とレンジ、コーデックは Writer 側で決め、通知された色と実際に保存した画素に対応する色タグを設定します。

## 映像と音声を受け取る

`WriteColorManagedVideo` が受け取る `ColorBitmapView` には、`Bitmap`、描画環境の `GraphicsDevices`、面の `Description`、更新と色情報の `Info` がそろっています。数値 RGB の色空間は `frame.Info.ImageInfo.Color` の `RgbFrameColor.ColorSpace` から読み取れます。

ビューとそのビットマップは、コールバック中かつ同じスレッドで借ります。非同期で使う画素は Writer 自身の GPU・CPU リソースにコピーし、コールバックから戻る前にコピーの完了を確認します。音声は標準の `WriteAudio` で受け取ります。

コピーを提出した後に完了を確認できない場合、コピー先と関連資源を再利用・解放せず隔離し、同じコールバックから例外を返します。ホストは例外を受けて貸出元を隔離します。コールバックが成功するとホストは貸出元を再利用できます。

## 設定画面から出力色を読む

`GetVideoConfigView` の実行中に、ホストが `IProjectOutputReader` を実装していれば `BindProjectOutput(this, videoInfo)` を呼べます。返された読み取り関数をその画面のスレッドで呼び出すと、同じプロジェクトの現在の `ProjectOutputIntent` が得られます。画面を閉じるかプロジェクトを切り替えると `StaleUpdate` になります。読み取れない場合は標準の設定表示を使います。実際の書き出しには `PrepareColor` の値を使います。

## D3D11 のテクスチャを変換する

ホストが `IColorTextureTransforms` を実装していれば、`Prepare` にデバイス、寸法、入力と出力の `ColorSpace`、`ColorMapping`、SDR 白と出力ピークを指定できます。入力は絶対輝度が決まった乗算済み FP32、出力は黒背景の不透明な FP32 です。出力は D65 の BT.709／BT.2020 のガンマ 2.4、BT.709／D65 の sRGB、BT.2100 PQ、BT.2100 HLG（1000 nit、ガンマ 1.2）に対応します。SDR 出力では出力の `Luminance` を `LuminanceDefinition.ReferenceWhite(sdrWhiteNits)` と一致させ、出力ピークも白と同じ値にします。`ColorMapping` はトーンが `RgbClip` または `Mobius`、色域が `RgbClip` または `LuminancePreservingSoftCompression` のみ対応します（それ以外は `NotSupportedException`）。

`Dispatch(context, source, ref submitted)` には同じデバイスの即時コンテキストと、単一面・単一ミップ・非 MSAA の `R32G32B32A32_FLOAT` 入力 SRV を渡します。ワーカーでも処理器とコンテキストを直列化してください。出力の `EncodedTexture` と `EncodedView` は次の書き込みか破棄まで借用できます。GPU の最終使用を確認してから入力を再利用し、処理器を破棄します。`submitted` が真で完了が不明なときは、入力側も隔離し、処理器に `IsolateMemory()` を呼んでから破棄します。

## 確定・中止・終了

| メソッド / プロパティ | 使用する条件 |
| --- | --- |
| `CompleteInput()` | 通常終了時に映像と音声の受付を締め、確定前の出力を仕上げます。 |
| `CommitOutput()` | 仕上げ済みの出力を確定します。失敗時には既存の出力を保持します。 |
| `AbortOutput(Exception? error)` | 確定前に失敗したときや、ユーザーが取り消したときに処理を中断します。 |
| `Completion` | `Dispose` の後に、Writer が所有する処理とリソース返却が完了した時点で終了する `Task` です。 |

### 実装スケルトン

次の抽象クラスはプロジェクト出力色を選び、画像の実体と同じ更新のメタデータを Writer 固有の処理へ渡します。サブクラスでエンコード、コピーの完了確認、各終了処理を実装します。

```csharp
using System;
using System.Threading;
using System.Threading.Tasks;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.FileWriter;
using YMM4ColorManagementPlugin.Rendering.DirectX;
using YukkuriMovieMaker.Plugin.FileWriter;

public abstract class ProjectOutputWriter : IColorVideoFileWriter
{
    public TimelineRgbSpace VideoInput => TimelineRgbSpace.ProjectOutput;
    public abstract VideoFileWriterSupportedStreams SupportedStreams { get; }
    public abstract Task Completion { get; }

    public abstract void PrepareColor(ColorWriterSessionInfo info, CancellationToken cancellationToken);

    public void WriteColorManagedVideo(scoped ColorBitmapView frame)
    {
        WriteBorrowedBitmap(frame.Bitmap, frame.Description, frame.Info);
    }

    // コールバックから戻るまでに読み取り、または所有資源へのコピーを完了します。
    protected abstract void WriteBorrowedBitmap(ID2D1Bitmap1 bitmap,
        ColorSurfaceDescription description, ColorGraphInfo info);

    public abstract void WriteVideo(byte[] frame);
    public abstract void WriteAudio(float[] samples);
    public abstract void CompleteInput();
    public abstract void CommitOutput();
    public abstract void AbortOutput(Exception? error);
    public abstract void Dispose();
}
```

## 関連ドキュメント・ソース

- [フレームの所有権と有効期間](../reference/frame-contract.md#所有権と有効期間)
- [Writer の公開型](../../../src/YMM4ColorManagementPlugin/Rendering/DirectX/Writers/IColorVideoFileWriter.cs) / [Writer 向け補助サービス](../../../src/YMM4ColorManagementPlugin/Rendering/DirectX/Writers/WriterServices.cs)
- [同梱 FFmpeg 出力](../../internals/components/ffmpeg-writer.md)
