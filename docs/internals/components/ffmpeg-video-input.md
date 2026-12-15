# FFmpeg 動画入力

タイムラインに PQ 動画を置いたとき、動画入力の責務は「指定時刻の画素を復号して RGB に戻し、その RGB が PQ 符号値であることを次段へ伝える」ことです（この段階でモニター用の SDR 画像へ変換してしまうと、後段の CST で HDR の明部を処理できなくなります）。

標準・カラーマネジメント両方の動画入力は `YMM4ColorManagementPlugin.FileSource.FFmpeg.dll` が提供します。入力側が YMM4 同梱 FFmpeg の利用可否と素材オープン可否を判断し、プラグイン本体が配置・プロジェクトごとの条件と高精度フレームの受取口を提供します。

## タイムライン上の素材を読む

1. YMM4 の標準ファクトリーが動画入力を選びます。中核がない場合、`FFmpegVideoFileSourcePlugin.CreateVideoFileSource` が標準ソースを作ります。
2. 管理時は選択された `IVideoColorInputPlugin.OpenVideo` に生成条件を渡します。復号ソースと復号面は動画入力が所有し、中核は `IVideoColorSource.ReadFrame` で各更新の画素を受け取ります。
3. **更新への結び付けと RGB 再構成**: プラグイン本体が `Attach` で接続し、対象時刻の標準更新を `BeginUpdate` の範囲へ結び付けます。フレームやコーデック等から得た原色・伝達関数・行列・レンジとその採用根拠を扱い、YCbCr の場合はレンジを展開して行列から RGB 符号値を再構成します。
4. **フレームの受け渡し**: `TryAcquireFrame` で本体が受け取る `DecodedVideoFrame` には、乗算済み RGBA の FP32 面・実際の色・素材時刻・表示時刻・継続時間・寸法と変形が含まれます。PQ 入力であれば、輝度復号の判断を色定義と一緒に CST やタイムライン変換へ渡せます。

### 色情報の判定ルール

- **項目別の個別判定**: 原色・伝達関数・行列・レンジはそれぞれ独立して判定します。有効な手動指定があればそれを使い、自動ではフレーム・コーデック・コンテナーの情報を調べます。
- **競合と不足の扱い**: たとえば有効な伝達関数の記録が PQ と BT.709 に分かれている場合はその項目を競合とみなします。情報不足を既定値で補えるかどうかは入力方針で決まります。
- **アルファ**: 不透明な動画ではアルファを `1` として出力します。対応するアルファ付き形式（`bgra`、`rgba`、`yuva444p10le`、`yuva444p12le`）ではストレートアルファを正規化して乗算済み RGBA へ変換し、未対応のアルファ形式は非対応とします。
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

YMM4 の標準ファクトリーが選んだ動画ソースからフレームを読む経路です。外部プラグインは公開 SDK の `Attach` で動画ソースに接続し、標準更新後に `UseOutput` で画像と色情報を借ります。同梱の図形などは内部のファイル RGB 読取りを使います。 [静止画・動画を読む](../../sdk/guides/frame-access.md#静止画動画を読む)

- **渡される画像と条件**: 同梱 FFmpeg は選択済みソースの次の更新から**量子化前の FP32 と素材色**を渡し、読取り側で保持できる不変画像にしてから復号側のプール枠を返します。借用できるのは、素材ソースの変形が「等倍・回転なしの整数画素移動」である場合です（後段の扇形描画で補間が必要な場合は線形光で処理します。詳しくは[扇形の模様を描く](../architecture/timeline-composition.md#扇形の模様を描く)を参照）。
- **内部リーダー `UpdateAndAcquire` の挙動**: 標準の `Update` を 1 回呼びます。更新が成功しても対象表現が発行されなければ `null` を返すため、呼び出し側は同じ更新の標準 `Output` を使えます。更新自体が失敗した場合は例外が呼び出し側へ届きます。

## GPU 入力の発行と取消

同じキューの投入順で読取りを保証できる場合は、CPU で完了を待たずに発行します。同期発行ではコピーと変換に共通の期限を使い、期限に達した時点でもう一度完了を照会します。プレビューは通常 100 ms、先行復号の未完了コピーを同じキューの後続変換 Fence で確認する場合は暫定 300 ms、書き出しは 10 秒です。これは GPU 完了待ちの期限で、シーク全体の制限時間ではありません。

新しい要求が届くと、古いプレビューの待機を取り消し、発行直前にも世代を照合します。投入済みの面は完了を確認するまで再利用しません。完了を証明できなくなった世代は停止し、対象の資源を隔離します。

### ProRes 422 の Vulkan 復号と代替経路

同じ描画アダプター（LUID）と画像配置（既定または Linear）の素材は、FFmpeg の Vulkan 論理デバイスを共有します。素材の先行オープン時に再生中のコピー命令の記録を妨げないよう、最初に作成したデバイスの参照をプロセス内に保持します。素材をすべて閉じてもデバイス用のメモリは残ります。各素材は対応する画像寸法を確認してから独立の参照を受け取り、復号状態・共有面・フェンスは素材ごとに管理します。

ブリッジで `VK_ERROR_DEVICE_LOST` を検出した場合は、該当するデバイスの保持参照だけを外します。使用中の参照は各所有者が解放し、次のオープンで新しいデバイスを作成できます。通常終了時には保持参照を解放します。ドライバーの初期化などでロックを取得できない場合は、終了を待たせずプロセスの終了に回収を委ねます。

不透明な 10 ビットの ProRes 422 は、対応環境で描画に使う D3D11 アダプターと同じ GPU を Vulkan 復号に使います。初回フレームの観測時に共有面と同期資源を準備し、通常のフレーム要求で Vulkan から D3D11 の 16 ビット整数面へ 3 面をコピーします。色変換はこの共有面を GPU 上で読み、素材色の FP32 RGB を発行します。

共有先は NT ハンドルで取り込み、各面の Keyed Mutex で読み書きを同期します。Vulkan はキー 0 を取得し、コピー後にキー 1 を返します。D3D11 は 3 面のキー 1 がそろってから色変換を行い、読み取りコマンドの送出後にキー 0 を返します。出力 RGB の完了は共有面の返却と別に追跡します。必要な拡張や共有形式を利用できない場合は、別の共有方式を試さず CPU 復号へ進みます。

初回観測で既定配置のパケット送信またはフレーム受信が `AVERROR(ENOMEM)` を返し、パケットに破損フラグがなければ、元の候補を解放して `linear_images=1` で一度開き直します。この戻り値は画像確保の失敗を判定する手掛かりです。物理ビデオメモリの残量は別途入力予算で管理します。GPU 復号や共有を開始できない場合は、安全に回収できる範囲で CPU 復号へ進みます。アルファ面を持つ ProRes 4444 系は CPU で復号します。

Intel UHD 770（PCI ID `8086:A780`）では、制限された環境で初回の画像確保中に異常終了する場合があります。Vulkan デバイスの作成前に Windows のトークンを確認し、AppContainer、低整合性、スレッドの偽装中、判定できない場合は最初から CPU で復号します。偽装がなく AppContainer 外で中整合性以上の場合は、通常の NT 共有の条件を確認します。

開き直すときも同じ期限と入力メモリ台帳を使います。取消、期限超過、入力予算の拒否、デバイス喪失、投入済みの GPU 処理の完了不明は再試行の対象外です。初回発行後のフレーム失敗は初期化に戻しません。CPU 復号と Vulkan 復号で FFmpeg が返す整数コードには差が生じることがあります。

入力診断の JSON イベント（`video-input-source-activation`）では `initialBackend`、`initialObservationFailure`、`softwareReopened`、`decodeBackend`（標準出力ログ `YMM4_VIDEO_INPUT_ACTIVATION_DIAGNOSTICS=1` ではそれぞれ `initial`、`initialObservation`、`softwareReopened`、`decoder`）で最初の候補から採用結果まで追跡できます。`attempts` には試行順、実フレーム配置、観測段階のネイティブ戻り値、共有準備の結果が記録されます。フレームの共有・発行結果は `video-input-prores-vulkan-d3d11` で確認できます。

共有コピーで `vkWaitForFences returned VkResult 2.` が出た場合は、例外メッセージに続く JSON を確認します。`YMM4_VIDEO_INPUT_DIAGNOSTICS_DIRECTORY` を設定した場合は、上記イベントの `error` にも残ります。`timestamp` は待機から戻った時刻、`threadId` はマネージドスレッド ID です。

- `budgetMs` はコピーの期限です。待機開始までの `beforeWaitMs` には準備（`preparationMs`）、命令記録とフレームのロック（`recordMs`）、キューのロック待ち（`queueLockMs`）、投入（`submitMs`）などが含まれます。`remainingMs` が 0 なら、待機開始時点で期限を使い切っています。
- `waitMs` はフェンス待ちの呼び出し時間、`totalMs` はコピー開始から待機終了までの時間です。復号や後続の色変換、診断の照会時間は含みません。
- `semaphores` は Y、Cb、Cr 順です。照会成功（`result` が 0）の場合、`counterValue` が `waitValue` 未満なら照会時にも前段の通知を待っています。`signalValue` 以上なら照会までにコピーの通知値に達しています。照会は期限切れの後なので、期限時点の完了は保証しません。照会できなければ `counterValue` は null です。

## 関連ソース

- [VideoSourceFactoryConnection.cs](../../../src/YMM4ColorManagementPlugin/Integration/Ymm4Connections/InternalHooks/FileSources/VideoSourceFactoryConnection.cs)（動画入力の接続）
- [SourceColorResolver.cs](../../../src/YMM4ColorManagementPlugin/FileSource/FFmpeg/SourceRgb/Planning/SourceColorResolver.cs)（色の判定）
- [SourceRgbReconstructionPlanner.cs](../../../src/YMM4ColorManagementPlugin/FileSource/FFmpeg/SourceRgb/Planning/SourceRgbReconstructionPlanner.cs)（入力形式の条件）
- [VideoColorInput.cs](../../../src/YMM4ColorManagementPlugin/Rendering/DirectX.Runtime/Frames/VideoColorInput.cs)（管理動画フレームの発行）
- [FfmpegVideoInputFactory.cs](../../../src/YMM4ColorManagementPlugin/FileSource/FFmpeg/Input/FfmpegVideoInputFactory.cs)（復号候補の選択と再試行）
- [FfmpegVideoInputSession.cs](../../../src/YMM4ColorManagementPlugin/FileSource/FFmpeg/Input/FfmpegVideoInputSession.cs)（動画の更新と発行条件）
- [FfmpegVideoSource.FileRgb.cs](../../../src/YMM4ColorManagementPlugin/FileSource/FFmpeg/Input/FfmpegVideoSource.FileRgb.cs)（同梱 FFmpeg のファイル RGB 読取り）
