# フレームの契約

`FrameLease` は、GPU 画像への借用と、その画素の色定義・画素形式・更新 ID をまとめた公開型です。色と画素の意味については[色と画素の契約](color-and-pixel-contract.md)を参照してください。

## 更新 ID と利用スレッドの条件

- **`ColorUpdateId` による識別**: ソースと個別の更新を識別します。同じ時刻を描き直した場合でも、新しい更新には別の ID が付きます。`TryAcquireUpdated` に期待する ID を指定すれば、別のソースや古い更新との取り違えを防げます。
- **スレッド・コンテキストの制約**: 描画セッションに結び付いた画像は、そのセッションを取得した描画スレッドとコンテキストでのみ使用してください。

## 所有権と有効期間

API から受け取るオブジェクトごとの所有権と利用ルールは次のとおりです。

| 受け取るもの | 所有権と利用条件 |
| --- | --- |
| リーダーや変換サービスが返す `FrameLease` | 呼び出し側が `Dispose` します。破棄するまでの間、`Frame.Pixels.Image` を参照できます。 |
| `TryAdoptImageWithColor`（または `TryAdoptImage`）へ渡した自前画像 | 採用が成功した時点で、画像本体の所有権がプラグイン本体へ移ります。返された `FrameLease` は呼び出し側が `Dispose` します。 |
| `RenderBitmap` / `ConvertToBitmap` が返す `ColorManagedBitmap` | 呼び出し側が所有する CPU 読み取り用ビットマップです。読み終えたら `Dispose` してください。 |
| Writer の `ColorBitmapView` | `WriteColorManagedVideo` の呼び出し中かつ同じスレッドでのみ有効です。後で使う画素は Writer 自身の資源へコピーし、戻る前にコピーの完了を確認します。 |

## 描画に使う画像の保持（`ColorDrawScope`）

`ColorDrawScope.Track` に登録した画像は、GPU の描画が終わるまでプラグイン本体が保持します。描画結果に応じて、必ず次のいずれかでスコープを終了してください。

| 状況 | 呼ぶ操作 |
| --- | --- |
| `EndDraw` が成功した | `CompleteDraw()` を呼び、`Completion` で GPU 利用の完了結果を確認する。 |
| 描画を提出したか不明になった | `AbortDraw()` を呼ぶ。 |
| 提出前に描画を取りやめた | `Dispose()` する。 |

## 関連ドキュメント・ソース

- **SDK ガイド**:
  - [タイムラインを読む](../guides/frame-access.md#タイムラインを読む)
  - [外部の映像エフェクトで画素と色を渡す](../guides/video-effects.md)
  - [Writer で映像と音声を受け取る](../guides/writer.md#映像と音声を受け取る)
- **内部仕様（参考）**: [フレームと GPU 資源の寿命](../../internals/architecture/frame-lifetime.md)
- **公開型ソース**:
  - [FrameLease.cs](../../../src/YMM4ColorManagementPlugin/Rendering/DirectX/Frames/FrameLease.cs)
  - [ITimelineColorReader.cs](../../../src/YMM4ColorManagementPlugin/Rendering/DirectX/Frames/ITimelineColorReader.cs)
  - [ColorDrawScope.cs](../../../src/YMM4ColorManagementPlugin/Rendering/DirectX/Frames/ColorDrawScope.cs)
