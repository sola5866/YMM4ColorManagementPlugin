# フレームと GPU 資源の寿命

フレームは「今回の画像」と「その数値を読むための色定義」の組です。同時刻へシークし直した場合や編集後に再描画した場合は、同じ時刻でも別の更新として扱います。プラグイン本体はフレーム識別情報・発行元・描画コンテキストを照合し、別更新の色や別デバイスの面が混ざることを防ぎます。

外部プラグインからの取得手順は[公開 SDK のフレームの取得と借用](../../sdk/guides/frame-access.md)を参照してください。

## 子シーンをブラシで描く流れ

1. 親の描画中に `Integration` が、YMM4 の選んだ子シーンがその親に対応することを確認し、1 回の更新から画像と子シーンの実効色を取得します。
2. ブラシ側は親の描画色に合わせて必要な変換を加えます。プラグイン本体は借用が返された後も、親がその画像を使う描画が完了するまで必要な資源を保持します。
3. 独立したタイムライン更新では、対象ソースとその描画コンテキストで更新・取得を行います（親に組み込む子シーンと独立タイムラインでは、受付範囲と画像保持範囲が異なります）。

## CPU 側の返却と GPU 側の読み取り完了の違い

CPU 側のコールバックが終わった時点でも、GPU がまだその画像を読んでいることがあります。そのため、描画を投入した側と描画層で次のように完了を追跡します。

- **正常に描画を提出した場合**: 投入側が成功を報告し、プラグイン本体と描画層が GPU 完了を確認してから対象の面を再利用します。
- **描画が省略された場合**: 未使用の借用をそのまま閉じます。
- **提出後に完了を確認できない場合**: 影響する面を隔離（再利用対象から除外）し、次の描画による上書きを防ぎます。

## 取得物ごとの所有者と有効期間

| 取得するもの | 所有者と有効期間 |
| --- | --- |
| カラーマネジメント参加済みの標準タイムラインソースの `Output` | ソースが所有する BGRA8 画像。次の更新またはソース破棄まで参照できる。 |
| `RenderD2D1Bitmap(out bounds)` の結果 | 黒下地に描いたビットマップを呼び出し側が所有し、使い終えたら解放する（範囲情報も一緒に返る）。 |
| `IGpuRgbRead` の画像 | ソースの色が付いた読み取り専用の借用。借用中に描画コマンドを記録し、画像本体の解放は発行側へ委ねる。 |
| SDK の `FrameLease` | 呼び出し側が借用を保持・破棄する。描画スコープへ登録した画像は GPU 利用完了まで描画層が保持する。 |
| カラーマネジメント対応 Writer が `WriteColorManagedVideo` で受ける画像 | この呼び出し中のみ借用できる。後でエンコードする画素は、戻る前に Writer 所有の面へ取り込む。 |

## 終了時の受付停止と資源解放

起動時に取得した機能接続は後続の生成で再利用できますが、個々の借用は該当する更新・呼び出し・スレッドの範囲でのみ有効です。終了処理の開始時には次の順で安全に閉じます（詳しくは[起動から終了まで](ymm4-integration.md#起動から終了まで)を参照）。

1. 新規受付を閉じる。
2. 受付済みの入力は受取先が有効な間に採用し、受取先が破棄済みなら結果を返却する。
3. CPU・GPU の処理完了を確認した後で、デバイスなどの依存資源を解放する。

## 関連ドキュメント・ソース

- **公開 SDK**: [Writer で映像と音声を受け取る](../../sdk/guides/writer.md#映像と音声を受け取る) / [フレームの契約](../../sdk/reference/frame-contract.md)
- **関連ソース**:
  - [NativeTimelineCompositionConnection.Reads.cs](../../../src/YMM4ColorManagementPlugin/Integration/Composition/Timeline/NativeTimelineCompositionConnection.Reads.cs)（対象ソースと親の照合）
  - [NativeTimelineCompositionConnection.SceneBrush.cs](../../../src/YMM4ColorManagementPlugin/Integration/Composition/Timeline/NativeTimelineCompositionConnection.SceneBrush.cs)（子シーンを描くブラシ）
  - [IColorManagedSourceReads.cs](../../../src/YMM4ColorManagementPlugin/Rendering/DirectX/Adapters/IColorManagedSourceReads.cs)（内部ソース読取り）
  - [DirectXCompletionMarker.cs](../../../src/YMM4ColorManagementPlugin/Rendering/DirectX/Execution/Completion/DirectXCompletionMarker.cs)（GPU 完了マーカー）
  - [StandardTimelineImageConnection.cs](../../../src/YMM4ColorManagementPlugin/Integration/Ymm4Connections/InternalHooks/TimelineOutput/StandardTimelineImageConnection.cs)（標準画像の取得）
