# カラーマネジメント対応 Writer を作る

YMM4 の標準 `CreateVideoFileWriter` から `IColorVideoFileWriter` を実装した Writer を返すことで、乗算済み FP32 の映像フレームと色情報を受け取ってファイルへ書き出せます。

## 書き出しの入力色を選ぶ

`IColorVideoFileWriter.VideoInput` で受け取りたい色空間を指定します。

- `TimelineRgbSpace.Timeline`: 合成に使う作業色（タイムラインカラースペース）の画素を受け取ります。
- `TimelineRgbSpace.ProjectOutput`: プロジェクト出力色へ変換済みの画素を受け取ります。

書き出し開始時にプラグイン本体が入力色と経路を確定し、`PrepareColor(ColorWriterSessionInfo info, CancellationToken cancellationToken)` で実際の入力色とプロジェクトの出力意図を渡します。ファイルに記録する色空間・レンジ・コーデックは、その入力に合わせて Writer 側が決定します。

## 映像と音声を受け取る

- **映像（`WriteColorManagedVideo`）**: 引数の `ColorBitmapView` は、**このコールバックの実行中かつ同じスレッドでのみ**有効な乗算済み FP32 画像です。
  - コールバック終了後も画素を使う場合は、戻る前に Writer 自身の GPU/CPU リソースへコピーし、コピーの完了を確認してください。
  - `session.TryBorrowWriterFrame(frame)` で `FrameLease` として借り直した画像も、同じコールバック内での色変換や同期読み戻しにのみ使用できます。
- **音声（`WriteAudio`）**: YMM4 標準の `WriteAudio` で受け取ります。

## 確定・中止・終了

書き出しの終了処理は次のメソッドで区別されます。

| メソッド / プロパティ | 役割 |
| --- | --- |
| `CompleteInput()` | 通常終了時に映像・音声の入力を締め切り、出力を仕上げる。 |
| `CommitOutput()` | 仕上げ済みのファイルを確定する（失敗時は既存の出力を保持する）。 |
| `AbortOutput(Exception? error)` | 確定前の失敗やユーザーキャンセル時に呼ばれる。 |
| `Completion` | `Dispose` の後、Writer が所有する処理とリソースの返却がすべて完了したときに終了する `Task`。 |

### 実装スケルトン

```csharp
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.FileWriter;
using YMM4ColorManagementPlugin.Rendering.DirectX;

public sealed class MyColorVideoWriter : IColorVideoFileWriter
{
    public TimelineRgbSpace VideoInput => TimelineRgbSpace.ProjectOutput;

    public void PrepareColor(ColorWriterSessionInfo info, CancellationToken cancellationToken)
    {
        // info の入力色とプロジェクト出力意図をもとに、エンコーダーと色タグを準備する
    }

    public void WriteColorManagedVideo(ColorBitmapView frame)
    {
        // frame.Bitmap / frame.ColorSpace はこの呼び出し中のみ有効
        // 後段で非同期エンコードする場合は、戻る前に Writer 所有の面へコピーを完了させる
    }

    public void CompleteInput() { /* 入力を締め切る */ }
    public void CommitOutput() { /* 出力ファイルを確定する */ }
    public void AbortOutput(Exception? error) { /* 中止・後始末を行う */ }

    public Task Completion => Task.CompletedTask;

    // IVideoFileWriter（WriteAudio / WriteVideo / Dispose 等）の実装は省略
}
```

## 関連ドキュメント・ソース

- **公開仕様**: [フレームの所有権と有効期間](../reference/frame-contract.md#所有権と有効期間)
- **公開型ソース**: [IColorVideoFileWriter.cs](../../../src/YMM4ColorManagementPlugin/Rendering/DirectX/Writers/IColorVideoFileWriter.cs)
- **内部仕様（参考）**: [同梱 FFmpeg 出力](../../internals/components/ffmpeg-writer.md)
