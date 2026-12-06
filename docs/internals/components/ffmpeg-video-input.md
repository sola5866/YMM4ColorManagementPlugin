# FFmpeg 動画入力

タイムラインに PQ 動画を置いたとき、動画入力の責務は「指定時刻の画素を復号して RGB に戻し、その RGB が PQ 符号値であることを次段へ伝える」ことです（この段階でモニター用の SDR 画像へ変換してしまうと、後段の CST で HDR の明部を処理できなくなります）。

標準・カラーマネジメント両方の動画入力は `YMM4ColorManagementPlugin.FileSource.FFmpeg.dll` が提供します。入力側が YMM4 同梱 FFmpeg の利用可否と素材オープン可否を判断し、プラグイン本体が配置・プロジェクトごとの条件と高精度フレームの受取口を提供します。

## タイムライン上の素材を読む

1. **ソースの生成**: YMM4 が `FFmpegVideoFileSourcePlugin.CreateVideoFileSource` を呼びます。本体は起動時に `video-input` の接続を確定しており、初回生成から用途とプロジェクト設定に応じて標準ソースまたは管理ソースを作成します（詳しくは[接続に参加する条件](../architecture/ymm4-integration.md#接続に参加する条件)を参照）。
2. **管理アダプターの解決**: 管理経路では `Integration` が `IColorManagedVideoFileSourceAdapter<TPlugin>` を解決して生成条件を渡し、埋め込みアダプターが `FfmpegManagedVideoSource` を生成します（復号ソースと復号面は動画入力側が所有します）。
3. **更新への結び付けと RGB 再構成**: プラグイン本体が `Attach` で接続し、対象時刻の標準更新を `BeginUpdate` の範囲へ結び付けます。フレームやコーデック等から得た原色・伝達関数・行列・レンジとその採用根拠を扱い、YCbCr の場合はレンジを展開して行列から RGB 符号値を再構成します。
4. **フレームの受け渡し**: `TryAcquireFrame` で本体が受け取る `DecodedVideoFrame` には、乗算済み RGBA の FP32 面・実際の色・素材時刻・表示時刻・継続時間・寸法と変形が含まれます。PQ 入力であれば、輝度復号の判断を色定義と一緒に CST やタイムライン変換へ渡せます。

### 色情報の判定ルール

- **項目別の個別判定**: 原色・伝達関数・行列・レンジはそれぞれ独立して判定します。有効な手動指定があればそれを使い、自動ではフレーム・コーデック・コンテナーの情報を調べます。
- **競合と不足の扱い**: たとえば有効な伝達関数の記録が PQ と BT.709 に分かれている場合はその項目を競合とみなします。情報不足を既定値で補えるかどうかは入力方針で決まります。
- **アルファ**: 同梱の管理入力は不透明な動画を扱い、対応する再構成経路ではアルファを `1` として出力します。
- **主なタグの解釈**:
  - BT.709 原色で sRGB と明示された素材 → sRGB 伝達関数
  - BT.2020 SDR の 10 bit・12 bit タグ → 表示基準 SDR としてガンマ 2.4
  - PQ／HLG → それぞれの HDR としての意味を保持

### シーク・破棄の扱い

シーク時は要求時刻に対応する更新を取り直します。先読み済みの復号結果があっても、別の更新で発行した画像を今回のフレームとして渡すことはありません。ソース破棄時は、本体側の接続と入力側が所有する処理の完了を追跡します。

### 標準出力経路での見え方

標準出力・カラーマネジメント動画・模様向け読取りは、復号から素材色の FP32 RGB 生成までを共有します。標準出力では復号・レンジ展開・行列変換後の RGB を `round(clamp(RGB, 0, 1) × 255)` で BGRA8 に量子化して YMM4 の標準 sRGB 表示へ渡すため、見え方は素材の色空間によって次のように異なります。

- **sRGB**: ほぼ同じ見え方
- **ガンマ 2.4**: 中間調が明るく見える
- **BT.2020 SDR**: 彩度が下がって見える
- **PQ／HLG**: HDR 表示に対して彩度・輝度・コントラストが下がる場合がある

## ブラシなどから動画ファイルを画像として読む

YMM4 の標準ファクトリーが選んだ動画ソースからフレームを読む経路です。外部プラグインは公開 SDK の `TryAttachVideo` → `TryAcquireUpdated` を使い（詳しくは[静止画・動画を読む](../../sdk/guides/frame-access.md#静止画動画を読む)）、同梱の図形などは内部のファイル RGB 読取り口を使います。

- **渡される画像と条件**: 同梱 FFmpeg は選択済みソースの次の更新から**量子化前の FP32 と素材色**を渡し、読取り側で保持できる不変画像にしてから復号側のプール枠を返します。借用できるのは、素材ソースの変形が「等倍・回転なしの整数画素移動」である場合です（後段の扇形描画で補間が必要な場合は線形光で処理します。詳しくは[扇形の模様を描く](../architecture/timeline-composition.md#扇形の模様を描く)を参照）。
- **内部リーダー `UpdateAndAcquire` の挙動**: 標準の `Update` を 1 回呼びます。更新が成功しても対象表現が発行されなければ `null` を返すため、呼び出し側は同じ更新の標準 `Output` を使えます。更新自体が失敗した場合は例外が呼び出し側へ届きます。

## 関連ソース

- [VideoInputConnection.cs](../../../src/YMM4ColorManagementPlugin/FileSource/FFmpeg/Connection/VideoInputConnection.cs)（動画入力の接続）
- [SourceColorResolver.cs](../../../src/YMM4ColorManagementPlugin/FileSource/FFmpeg/SourceRgb/Planning/SourceColorResolver.cs)（色の判定）
- [SourceRgbReconstructionPlanner.cs](../../../src/YMM4ColorManagementPlugin/FileSource/FFmpeg/SourceRgb/Planning/SourceRgbReconstructionPlanner.cs)（入力形式の条件）
- [FfmpegManagedVideoSource.cs](../../../src/YMM4ColorManagementPlugin/FileSource/FFmpeg/ColorManagement/Adapter/VideoInput/FfmpegManagedVideoSource.cs)（管理動画フレームの発行）
- [FfmpegVideoInputSession.cs](../../../src/YMM4ColorManagementPlugin/FileSource/FFmpeg/Execution/FfmpegVideoInputSession.cs)（動画の更新と発行条件）
- [FileRgbPublisher.cs](../../../src/YMM4ColorManagementPlugin/FileSource/FFmpeg/ColorManagement/Adapter/FileRgb/FileRgbPublisher.cs)（同梱 FFmpeg のファイル RGB 読取り）
