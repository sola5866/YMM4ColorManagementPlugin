# 標準プレビューとカラーマネジメントプレビュー

単体構成とカラーマネジメント構成の両方で `YMM4ColorManagementPlugin.Preview.dll` を使います。

- **カラーマネジメント接続時**: YMM4 がその再生位置で合成した Working RGB を受け取り、現在のモニター条件に合わせて表示変換を行います。
- **プラグイン本体を使わない単体時**: YMM4 の標準 BGRA8 映像を sRGB として受け取り、通常 SDR 表示では有効なモニター ICC に合わせて補正します（ACM・HDR が有効な場合は標準 sRGB 映像をそのまま Windows へ渡します）。

表示設定の適用方法や競合時の操作は[モニターで見え方を確認する（ユーザーガイド）](../../user-guide/export.md#モニターで見え方を確認する)を参照してください。

## プレーヤーが 1 フレームを描く流れ

1. **FP32 画像の準備**: プラグイン本体が YMM4 の標準更新を受け、タイムライン色の FP32 画像を用意します。標準 `Output` は同じ更新の BGRA8 を返しますが、カラーマネジメント表示が有効でプレーヤー所有ソースと一致する場合は、標準画像が要求されるまで BGRA8 の生成を保留できます。
2. **フレームの借用**: 標準 `Draw` の時点で、同梱 Preview は YMM4 が描くソースに接続し、[公開 SDK の外部描画スコープ](../../sdk/guides/preview.md#外側の描画ループに参加する)から同じ更新の FP32 画像を借ります。
3. **表示変換と提示**: Preview の `Planning/` が画像の色・範囲と Windows の表示モード・SDR 白・ICC から表示計画を作成します。変換と提示面を用意し、YMM4 本体の `DrawImage` へ渡します。標準 `EndDraw` の結果を受け、公開 SDK の `RunDraw` と同じ描画バッチの実装で借用と GPU 資源を返却します。

### 無効時・失敗時のフォールバック

- 表示機能や共通変換が無効な場合は標準の提示面を使います。表示処理の途中で標準表示へ戻す場合は、必要に応じて提示面を復元します。
- 標準画像がタイムライン色の BGRA8 である場合、同じ更新が組み込み sRGB であれば sRGB 用 ICC 補正を適用し、非 sRGB なら標準 BGRA8 をそのまま提示します。
- 提出済み描画の完了を確認できなかった場合は、対象画像を隔離して失敗を報告します。

## 表示モードごとの変換経路

| 表示経路 | 完成した Working RGB から画面まで |
| --- | --- |
| 標準表示 | タイムラインカラースペースの成分を BGRA8 範囲へ収めて量子化し、通常の SDR 表示へ渡す（PQ などでもモニター向けトーンマッピングは行わない）。 |
| SDR・モニター ICC | 表示用に色を変換し、対象プロファイルに合わせた BGRA8 面へ描く（ICC 変換が成立しない場合に sRGB へ戻る経路あり）。 |
| SDR・自動カラーマネジメント（ACM） | タイムラインカラースペースを復号し、Windows の SDR 白など表示側条件を反映して線形 FP16 scRGB 面へ渡す。 |
| HDR | 表示側の白・輝度条件とプレビューのトーン設定を反映し、線形 FP16 scRGB 面へ渡す（ファイル用の PQ 符号化は Writer の責務）。 |

## 同じタイムラインを別の用途で読む場合

| 用途 / API | 渡される画像 |
| --- | --- |
| 標準 API の `Output` | その更新のタイムラインカラースペース成分を BGRA8 にした乗算済みアルファ画像。 |
| `RenderD2D1Bitmap` | 黒下地の所有ビットマップ。 |
| 公開 SDK の `Attach` と `UseOutput` | 元の FP32 成分と色を借りる。 [タイムラインを読む](../../sdk/guides/frame-access.md#タイムラインを読む)・[外部プレビューで描く](../../sdk/guides/preview.md) |
| 標準 Writer | プロジェクト出力 RGB から量子化した BGRA8。 |

### モニター移動・ICC 更新・オーバーレイの扱い

- ウィンドウを別モニターへ移動した場合は、表示先の識別情報と変換条件を再評価します。
- 単体の標準プレビューは停止中の表示先変更や ICC 更新も検出し、その時点の映像を再描画します（有効な ICC を取得できなければ標準 sRGB 表示）。
- ズーム・パン・編集オーバーレイは YMM4 の描画順に従い、モニター ICC はプレーヤーの映像部分に適用します。

## 関連ソース

- [PreviewPlayerDrawHooks.cs](../../../src/YMM4ColorManagementPlugin/Preview/Ymm4Connections/InternalHooks/PlayerDraw/PreviewPlayerDrawHooks.cs)（プレーヤーの描画接続）
- [PreviewDisplayRoutePlanner.cs](../../../src/YMM4ColorManagementPlugin/Preview/Planning/Routes/PreviewDisplayRoutePlanner.cs)（Windows 表示経路の選択）
- [WindowsPreviewOwner.NativeDraw.cs](../../../src/YMM4ColorManagementPlugin/Preview/Presentation/WindowsPreviewOwner.NativeDraw.cs)（映像の取得と描画後の返却）
