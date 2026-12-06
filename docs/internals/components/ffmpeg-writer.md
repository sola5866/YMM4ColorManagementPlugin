# FFmpeg でファイルに書き出す

Writer は編集済みの映像を、選択された配信用の色・解像度・画素形式・コーデックへ合わせてファイルに出力します。カラーマネジメント接続時は、プラグイン本体がタイムライン合成結果をプロジェクト出力色の FP32 RGB へ変換して Writer へ渡します（モニター ICC はプレビュー専用で、ここには適用しません）。

## 設定画面から出力の確定まで

1. **出力条件を決める**: カラーマネジメント接続時、`Integration` は同梱 Writer の `GetColorManagedConfigView` へプロジェクトの現在の出力色・基準白・ピークを読む手段を渡します。Writer は［プロジェクトに合わせる］か明示値かに従って出力色を決め、コーデック・画素形式・FFmpeg の対応状況を照合します。
2. **書き出しを開始する**: 同梱 Writer は起動時に `writer-output` と共通変換を個別に準備します。開始時に YMM4 から渡されたシーンを合成ルートとして作業色と出力意図を固定し、プロジェクト出力 FP32 を使う同梱 Writer は `color-transform` 版 2 の `export-output` を選びます（準備口が使えなければファイル作成前に理由を返します）。標準 BGRA8 の Writer は自前の SDR 処理を使います。
3. **各フレームを受け取る**: プラグイン本体がプロジェクト出力 RGB の GPU 面を `WriteColorManagedVideo` で渡します（負の成分や 1 を超える成分を含められます）。`FFmpegWriterReceiver` が更新・寸法・順序を確認し、`FfmpegWriterSession.WriteNativeFrame` で Writer 所有の面へコピーしてから後続のエンコードへ渡します（コピーの完了が不明な場合はコピー元も隔離します）。
4. **配信用の画素を作る**: 入力伝達関数を復号し、原色・指定のトーン／色域処理・出力伝達関数を適用します。選択形式に応じてサイズ・RGB または YCbCr の配置・クロマ間引き・ビット深度・レンジ（例：10 bit limited-range の無彩色黒は `Y = 64`、`Cb = Cr = 512`）を決めて FFmpeg へ渡し、実際の画素に一致する色タグをファイルへ書きます。
5. **確定または中止する**: 標準 Writer の通常終了は `Dispose` で確定します。カラーマネジメント経路では `CompleteInput` で入力を締め、`CommitOutput` で出力ファイルを確定します。確定前の失敗・取り消し時は `AbortOutput` が呼ばれ、GPU・キューの保持資源返却は `Completion` で追跡します（音声のみ出力は音声処理へ進みます）。

## Writer の種類ごとの受け渡し

| 条件 | 受け取る画素と扱い |
| --- | --- |
| 管理接続した同梱 FFmpeg Writer | プロジェクト出力色の FP32 RGB を受け取り、Writer 設定に従って配信色へ変換・量子化して記録する。 |
| 外部のカラーマネジメント対応 Writer | `IColorVideoFileWriter.VideoInput` で指定した作業色またはプロジェクト出力色の FP32 RGB を受ける。各フレームの借用は `WriteColorManagedVideo` 実行中のみ有効。 |
| カラーマネジメント参加タイムラインを標準 Writer へ出力 | プラグイン本体がプロジェクト出力 RGB を BGRA8 へ量子化して渡す。コンテナー・コーデック・色タグは受取側 Writer が管理する。 |
| FFmpeg Writer の単体使用 | YMM4 の標準 `CreateVideoFileWriter` から標準映像または音声 Writer を作り、標準 BGRA8 を BT.709 SDR として処理する。 |

> [!NOTE]
> プロジェクト出力 RGB を受ける外部 Writer は、受け取った色と入力形式に合わせて自前で変換できます。一方、PQ や HLG を選んだプロジェクトを標準 Writer へ渡すと BGRA8 の符号値になるため、それを BT.709 として記録すると中立パッチなどが HDR 表示より暗く見えます（拡張符号値の詳細は[出力 RGB の拡張符号値](../../sdk/reference/color-and-pixel-contract.md#出力-rgb-の拡張符号値)を参照）。

## 関連ドキュメント・ソース

- **公開 SDK**: [カラーマネジメント対応 Writer を作る](../../sdk/guides/writer.md)
- **関連ソース**:
  - [FFmpegVideoFileWriterPlugin.cs](../../../src/YMM4ColorManagementPlugin/FileWriter/FFmpeg/FFmpegVideoFileWriterPlugin.cs)（同梱 Writer の入口）
  - [FFmpegVideoFileWriterAdapter.cs](../../../src/YMM4ColorManagementPlugin/FileWriter/FFmpeg/ColorManagement/Adapter/FFmpegVideoFileWriterAdapter.cs)（本体に埋め込むアダプター）
  - [FFmpegWriterReceiver.cs](../../../src/YMM4ColorManagementPlugin/FileWriter/FFmpeg/ColorManagement/Adapter/FFmpegWriterReceiver.cs)（フレームの受取口）
