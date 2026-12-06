# フレームの取得と借用

リーダーから取得した `FrameLease` の `Frame`（`ColorManagedFrame`）には、画素・色定義・更新 ID がひとまとまりになっています。

| プロパティ | 内容 |
| --- | --- |
| `Frame.Pixels.Description` | 画素形式、描画範囲、DPI、アルファモード |
| `Frame.Pixels.Image` | 描画に使う `ID2D1Image`（取得した描画スレッド専用） |
| `Frame.Color` / `Frame.ColorOrigin` | 実際の色定義とその由来・状態 |
| `Frame.ColorSpace` | 数値 RGB の場合の `ColorSpace`（RGB 以外のときは `null`） |
| `Frame.UpdateId` | このフレームを発行した更新を識別する ID |

色と画素の詳細な意味は[色と画素の契約](../reference/color-and-pixel-contract.md)を参照してください。

## 静止画・動画を読む

YMM4 の標準ファクトリーが作成したソースにセッションから接続し、読み込みや更新の後に `TryAcquireUpdated` でフレームを借ります。

| 対象 | 接続方法と注意点 |
| --- | --- |
| **静止画** | 標準ファクトリーで読み込んだ `IImageFileSource` を `TryAttachImage` に渡します。ソースの `Output` が差し替わった場合は再接続します。ICC 付き原画を読み取る場合も、数値 RGB へ変換して返します。 |
| **動画** | 標準ファクトリーが選んだ `IVideoFileSource` に `TryAttachVideo` で接続します。ファイルを直接開く場合は `TryOpenVideo(path)` でソースを取得できます（取得したソースの所有権は呼び出し側にあります）。動画を自分で更新する場合は、標準の `Update` を一度呼んでから取得します。 |

```csharp
var request = new SourceReadRequest(SourcePrecision.Rgba32Float);
if (!session.TryAttachVideo(videoSource, request).TryGet(out var reader))
{
    return;
}

using (reader)
{
    // 自分で更新する場合は、先に標準の Update を呼ぶ
    var acquireResult = reader.TryAcquireUpdated();
    if (acquireResult.TryGet(out var lease))
    {
        using (lease)
        {
            var frame = lease.Frame;
            // frame.Pixels / frame.ColorSpace を利用する
        }
    }
    else
    {
        // 要求した表現が得られない場合は acquireResult.Status を確認し、
        // 標準画像で処理できるなら同じ更新の Output を使う
    }
}
```

## タイムラインを読む

YMM4 が生成した `ITimelineSource` を `TryAttachTimeline` に渡し、標準の `Update` が完了した後に `ITimelineColorReader` からフレームを取得します。

```csharp
if (!session.TryAttachTimeline(timelineSource).TryGet(out var reader))
{
    return;
}

using (reader)
{
    // 作業色（タイムラインカラースペース）を取得する場合
    if (reader.TryAcquireUpdated(TimelineRgbSpace.Timeline).TryGet(out var lease))
    {
        using (lease)
        {
            var updateId = lease.Frame.UpdateId;
        }
    }
}
```

取得する色空間は `TimelineRgbSpace` で選びます。

- `TimelineRgbSpace.Timeline`: 合成に使う作業色（タイムラインカラースペース）の画素を返します。
- `TimelineRgbSpace.ProjectOutput`: 同じ更新をプロジェクト出力色へ変換した画素を返します。

### 更新 ID の照合と再取得

`TryAcquireUpdated` に期待する `ColorUpdateId` を渡して照合できます。再生停止中も同じ更新を再取得できますが、同じ時刻であっても新しく更新し直した場合は別の ID になります。

### CPU から画素を読み取る（`RenderBitmap`）

GPU 画像ではなく CPU から読み取れるビットマップが必要な場合は `reader.RenderBitmap(...)` を使います。

- 既定値は `PixelFormat.Bgra8Unorm` と黒背景（`BitmapBackground.StandardBlack`）ですが、必要に応じて画素形式と背景を指定できます。
- 返された `ColorManagedBitmap` は呼び出し側が所有するため、読み終えたら `Dispose` してください。

## 借りた画像を描く

Direct2D の描画で `FrameLease` の画像を使うときは、GPU が読み終わるまでリソースを保持するため、`ColorDrawScope` を使います。

1. 描画を始める前に、必要な画像と変換結果をすべて取得し、画素形式と色を確認します。
2. `session.TryBeginDraw()` で `ColorDrawScope` を取得します。
3. YMM4 の描画コンテキストで `BeginDraw` を呼ぶ**前**に、描画に使うすべての `FrameLease` を `scope.Track(lease)` で登録します。
4. セッションを取得した描画スレッドとコンテキストで描画します。
5. `EndDraw` が成功したら `scope.CompleteDraw()` を呼び、最終結果を `scope.Completion` で確認します。
   - 描画コマンドを提出したか確認できない場合は `scope.AbortDraw()` を呼びます。
   - 提出前に描画を取りやめた場合は `scope.Dispose()` します。
6. 呼び出し側が取得した `FrameLease` は、使い終わった時点で `Dispose` して構いません（`Track` 済みの画像は GPU の描画完了までプラグイン本体が保持します）。終了時はリーダーと描画セッションを閉じ、呼び出し側が所有するソースや描画環境を解放します。

```csharp
if (!session.TryBeginDraw().TryGet(out var scope))
{
    return;
}

using (scope)
{
    if (scope.Track(lease) != ColorStatus.Success)
    {
        return;
    }

    deviceContext.BeginDraw();
    deviceContext.DrawImage(lease.Frame.Pixels.Image);
    deviceContext.EndDraw();

    if (scope.CompleteDraw() == ColorStatus.Success)
    {
        // GPU 利用の完了結果は scope.Completion で確認できる
    }
}
```

> [!NOTE]
> Writer のコールバックで受け取る画像には専用の有効期間とルールがあります。詳しくは[Writer で映像と音声を受け取る](writer.md#映像と音声を受け取る)と[フレームの契約](../reference/frame-contract.md)を参照してください。

## 関連ドキュメント・ソース

- **公開仕様**: [色と画素の契約](../reference/color-and-pixel-contract.md) / [フレームの契約](../reference/frame-contract.md)
- **公開型ソース**:
  - [FrameLease.cs](../../../src/YMM4ColorManagementPlugin/Rendering/DirectX/Frames/FrameLease.cs)
  - [ITimelineColorReader.cs](../../../src/YMM4ColorManagementPlugin/Rendering/DirectX/Frames/ITimelineColorReader.cs)
  - [ColorDrawScope.cs](../../../src/YMM4ColorManagementPlugin/Rendering/DirectX/Frames/ColorDrawScope.cs)
- **内部仕様（参考）**:
  - [WIC 静止画入力の標準入力と受付条件](../../internals/components/wic-image-input.md#標準入力と受付条件)
  - [FFmpeg 動画入力のファイル読取り](../../internals/components/ffmpeg-video-input.md#ブラシなどから動画ファイルを画像として読む)
