# フレームの契約

`ColorGraphView` は更新済みの Direct2D グラフと色情報の同期ビューです。`ColorSurface` は独立した GPU 面、`ColorManagedBitmap` は CPU ビットマップを表します。 [色と画素の契約](color-and-pixel-contract.md)

## 更新 ID と利用スレッドの条件

`ColorGraphInfo.UpdateId` はソースと個別の更新を識別します。同じ時刻を更新し直しても、新しい更新には別の ID が付きます。`UseOutput` に期待する ID を渡せば、別のソースは `WrongSource`、同じソースの古い更新は `StaleUpdate` と区別できます。

セッションに結び付いた画像は、そのセッションの描画スレッドと描画環境で使います。標準 `Output` の画素の意味は、成功した `Update` の後から次の変更開始まで有効です。次の更新、入力解除、破棄、デバイス失効は変更に当たります。`UseOutput` は、コールバック中のソースとの評価関係を保護します。

## 所有権と有効期間

| 受け取るもの | 所有権と利用条件 |
| --- | --- |
| `UseOutput` / `UseGraph` の `ColorGraphView` | コールバック中だけ借ります。`Image` を保存・解放せず、必要な評価をコールバック内で行います。 |
| `Materialize` の `ColorSurface` | 呼び出し側が所有し、使い終えたら破棄します。更新をまたいで画素を保持できます。同じセッションの `UseGraph` で描画時の原点を復元します。 |
| `RenderBitmap` の `ColorManagedBitmap` | 呼び出し側が所有し、使い終えたら破棄します。`Description` で物理画素数を確認し、`CopyPixels` で読みます。 |
| `WriteColorManagedVideo` の `ColorBitmapView` | Writer のコールバック内で借ります。後で使う画素は Writer 自身の資源へコピーし、戻る前にコピーの完了を確認します。 |

`ColorSurfaceDescription.Width` と `Height` は物理画素数、`DrawingBounds` はラスタ化した論理領域を DIP で表します。グラフの論理範囲は `GetDrawingBounds` で取得できます。無限の範囲を持つグラフをラスタ化する場合は、呼び出し側で有限の `Bounds` を指定します。

`ColorImageInfo.SourceDpi` が `null` の場合、グラフ全体に一つの元ラスタ DPI を割り当てられません。面化する DPI は指定を優先し、省略時は 96 DPI を使います。所有面を評価するときは、その `DrawingBounds` から負または非整数の原点も復元します。

## グラフを描く（`RunDraw`）

`RunDraw` は `BeginDraw`、描画、`EndDraw` と依存資源の退役を管理します。`ColorDrawContext.DrawImage` を通して借用グラフと変換ノードを登録します。登録済みの可変ノードは同じバッチ中に更新・解除しないでください。`ColorDrawTarget.Dpi` でバッチの描画 DPI を指定でき、`DeviceContext` からは同じバッチに編集用の図形などを描けます。

| 状況 | `RunDraw` の扱い |
| --- | --- |
| `EndDraw` が成功 | 描画を提出し、同一キューの順序、または必要な GPU 完了確認に従って依存を返します。提示は呼び出し側が行います。 |
| コールバックが例外を送出 | 対応する `EndDraw` を実行して提出を判断し、コールバックの例外を呼び出し側へ返します。 |
| `EndDraw` が失敗 | 提出の有無を確定できないため、影響する依存を隔離して再利用を防ぎます。 |

## 関連ドキュメント・ソース

- [タイムラインを読む](../guides/frame-access.md#タイムラインを読む)
- [外部プレビューのコード例](../guides/preview.md#描画の手順)
- [Writer で映像と音声を受け取る](../guides/writer.md#映像と音声を受け取る)
- [フレームと GPU 資源の寿命](../../internals/architecture/frame-lifetime.md)
- [グラフビューの公開型](../../../src/YMM4ColorManagementPlugin/Rendering/DirectX/ColorGraphView.cs)
- [描画コンテキストの公開型](../../../src/YMM4ColorManagementPlugin/Rendering/DirectX/ColorDrawContext.cs)
