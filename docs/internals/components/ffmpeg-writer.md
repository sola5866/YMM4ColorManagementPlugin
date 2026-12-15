# FFmpeg でファイルに書き出す

Writer は編集済みの映像を、選択された配信用の色・解像度・画素形式・コーデックへ合わせてファイルに出力します。カラーマネジメント接続時は、プラグイン本体がタイムライン合成結果をプロジェクト出力色の FP32 RGB へ変換して Writer へ渡します（モニター ICC はプレビュー専用で、ここには適用しません）。

## 設定画面から出力の確定まで

1. `GetVideoConfigView` でホストの `IProjectOutputReader` から画面専用の読み取り関数を取得し、現在の出力色、白、ピークを表示します。別プロジェクトへ切り替わると旧画面の参照は失効します。
2. 標準ファクトリーが作成した `FfmpegWriterSession` に、ホストが `PrepareColor` で書き出し時点の入力色と出力意図を渡します。管理映像には `IColorTextureTransforms` が必要です。中核のない単体配置では標準 BGRA8 用の SDR 処理を使います。
3. ホストは発行順、時刻、デバイス世代と貸出元を検証します。`WriteColorManagedVideo` は更新、色、寸法、実デバイスを確認し、負値や 1 を超える成分を保持した FP32 画像を Writer 所有の面へコピーします。コピーの完了が不明なら、Writer はコピー先を隔離して例外を返し、ホストが貸出元を隔離します。
4. Writer は入力伝達関数を復号し、原色変換、指定のトーン・色域処理、出力伝達関数を適用します。出力サイズ、RGB または YCbCr の配置、クロマ間引き、ビット深度、レンジに合わせて画素を作り、対応する色タグを記録します。例えば 10 bit limited-range の無彩色黒は `Y = 64`、`Cb = Cr = 512` です。
5. 映像の圧縮を終え、必要な HDR メタデータの追記と音声の多重化を行います。完成ファイルを確認してから出力先を置き換えます。

## Writer の種類ごとの受け渡し

| 条件 | 受け取る画素と扱い |
| --- | --- |
| 管理接続した同梱 FFmpeg Writer | プロジェクト出力色の FP32 RGB を受け取り、Writer 設定に従って配信色へ変換・量子化して記録する。 |
| 外部のカラーマネジメント対応 Writer | `IColorVideoFileWriter.VideoInput` で指定した作業色またはプロジェクト出力色の FP32 RGB を受ける。各フレームの借用は `WriteColorManagedVideo` 実行中のみ有効。 |
| カラーマネジメント参加タイムラインを標準 Writer へ出力 | プラグイン本体がプロジェクト出力 RGB を BGRA8 へ量子化して渡す。コンテナー・コーデック・色タグは受取側 Writer が管理する。 |
| FFmpeg Writer の単体使用 | YMM4 の標準 `CreateVideoFileWriter` から標準映像または音声 Writer を作り、標準 BGRA8 を BT.709 SDR として処理する。 |

> [!NOTE]
> プロジェクト出力 RGB を受ける外部 Writer は、受け取った色と入力形式に合わせて自前で変換できます。一方、PQ や HLG を選んだプロジェクトを標準 Writer へ渡すと BGRA8 の符号値になるため、それを BT.709 として記録すると中立パッチなどが HDR 表示より暗く見えます（拡張符号値の詳細は[出力 RGB の拡張符号値](../../sdk/reference/color-and-pixel-contract.md#出力-rgb-の拡張符号値)を参照）。

## 同梱 Writer が映像を圧縮する経路

通常は、GPU で整形した画素を CPU へ読み戻し、別プロセスの `ffmpeg.exe` の標準入力（stdin）へ順番に送ります。GPU 処理と送信は別々のワーカーが担当します。設定画面のコマンド表示は、この別プロセス用の引数です。

管理接続で次の条件をすべて満たす場合は、同じ D3D11 デバイスの P010 面から NVENC または AMF への直接入力を試します。直接入力で省くのは映像の CPU 読み戻しと stdin への転送です。借用した RGB 面からのコピー、配信色への変換、量子化は引き続き行います。

| [設定の判定](../../../src/YMM4ColorManagementPlugin/FileWriter/FFmpeg/Planning/Resolution/VideoEncodingRouteResolver.cs) | 自動選択の条件 |
| --- | --- |
| 実行方法 | YMM4 が解決する既定の FFmpeg。明示パス、［コマンドのみ］、映像・音声・コンテナーの追加引数、外部ジョブの指定がない。AMF の最終多重化で処理する FastStart 単独指定は許可する。 |
| 出力 | MP4、音声なしまたは AAC。入出力とも 3840×2160、同一フレームレート（60/1。NVENC は 30/1 も可）。 |
| 配信色 | BT.709 SDR、BT.2100 PQ または HLG。基準白 100 または 203 nit。HDR のピークは 1,000 nit。トーンと色域はクリップ、クリップ輝度は自動。 |
| 画素 | 入出力とも `p010le`（4:2:0、10 bit、limited、クロマ位置 left）。 |
| NVENC | `hevc_nvenc` または `av1_nvenc`、P4、CQ 20。GOP 長は未指定。B フレーム数は 60 fps で未指定・2・4、30 fps で未指定。 |
| AMF | `balanced`、GOP 長と B フレーム数は未指定。`hevc_amf` は CQP 18。`av1_amf` は CQP 80 または平均 20 Mbps・最大 40 Mbps・VBV 自動の VBR。 |

最初の映像面を受けたときに、[ホストの FFmpeg と ABI](../development/packaging-and-deployment.md#writer-が使う-ffmpeg) を照合します。NVENC は NVIDIA、AMF は AMD の非 UMA デバイスに限り、同一デバイスでの P010 書き込みとメモリ予算を確認します。FFmpeg のエンコーダーに D3D11 のハードウェア面を受け取れるか照会し、一覧で判断できない場合は実初期化で確認します。NVENC では初期化後に必要な面数と遅延も確認します。

条件を満たさない場合や、直接入力の初期化で非対応や容量不足を検出し、初回受理前に安全に後始末できた場合は stdin を使います。選択したエンコーダーや色設定そのものが使えない場合は失敗を返します。入力受理後のエラー、デバイス喪失、後始末の失敗では別経路へ切り替えません。

### 面の確保と返却

映像の転送先にかかわらず、最初の映像面で確定した入力コピー用キューの完了通知方式を次のフレームから描画側にも適用します。直接入力を試して容量不足で stdin に戻った場合も、確保済みの Event Query を使います。色変換の完了照会が長引いた場合は高分解能タイマーで照会間隔を空け、GPU の完了を確認してから面を返却します。

[FramePipelinePlan](../../../src/YMM4ColorManagementPlugin/FileWriter/FFmpeg/Planning/Plans/FramePipelinePlan.cs) は初期化時に入力面を最大 2 枚、読み戻し面を最大で入力と同数、送信用配列を最大 3 枚として、寸法・画素形式ごとの容量で上限を決めます。管理接続では最初の映像面のデバイス予算と CPU 側の余裕に応じて枚数を減らします。余分な面の確保時に容量が不足した場合は、投入前に予約と資源を返却して枚数を減らします。最小構成も確保できなければ書き出しを中止します。

直接入力では読み戻し面と送信用配列を確保しません。1 つのワーカーで面の取得から送信、最後の排出までを順に処理します。GPU で `AVFrame` の P010 面に輝度と色差を書き、Event Query で完了を確認してから表示順のタイムスタンプ（PTS）を付けて送ります。エンコーダーが参照を返し、再び書き込める面だけを使います。

AMF は 4 面を巡回し、面の容量に内部処理用の 384 MiB を加えて予約します。予算判定には入力面と色変換面も含めます。4 面とも使用中なら出力を取り出して返却を促し、10 秒で空かなければ中止します。中断時は未送信の参照を外し、取消と独立した 5 秒の期限で残りのパケットを最後まで取り出して破棄します。エンコーダーと面を解放する前に全 4 面の返却を確認し、回収処理中や未返却なら予約とともに隔離して失敗を通知します。

GPU の完了が不明なら関係する面と依存資源を隔離します。入力コピーの完了が不明な場合はコピー元も対象です。

### 量子化の丸め

両経路とも[同じ量子化関数](../../../src/YMM4ColorManagementPlugin/FileWriter/FFmpeg/OutputProcessing/Gpu/D3D11/Packing/GpuPackingShaderSource.cs)を使います。非負の出力範囲に収めた後に最も近い整数へ丸め、ちょうど半整数なら上の整数を選びます。例えば 10 bit limited の無彩色で Y′ が 3/8 の場合、64 + 876 × 3/8 = 392.5 は 393 になります。以前の偶数丸めと比べ、半整数で記録値が 1 増える場合があります。

## 音声とファイルの確定

映像の経路にかかわらず、音声は左右交互の有限な float 値を一時ファイルに順次記録します。左右一組が 1 標本です。音声が先に届いた場合も、同じ出力処理で受け付けます。入力を閉じた時点で映像の入力枚数と音声標本数から `ResolvedAudioSpan` が出力する音声の範囲を決めます。

圧縮済みの映像を最後まで取り出し、指定された HDR 静的メタデータを追記します。多重化が必要な場合は `ffmpeg.exe` が映像を再圧縮せずにコピーし、音声があれば指定形式にエンコードして結合します。音声のみの場合は映像処理を起動しません。

音声のない MP4 では、HDR 追記と映像コピー時のビットストリームフィルター（BSF）のどちらも不要なら、再多重化を省きます。HEVC AMF の 4:2:0 出力では、初期化情報の SPS が VPS より先に届きます。一時 MP4 で順序が整った後、映像コピー時に `hevc_metadata=chroma_sample_loc_type=0` を一度だけ適用して色差位置を明示します。このため、無音で HDR 追記がなくても再多重化します。FastStart を指定した場合は、最終ファイルを作る段階でのみ適用します。

管理接続では `CompleteInput` で入力を締めて完成ファイルを検査し、`CommitOutput` で出力先を置き換えます。確定前の失敗・取消時は `AbortOutput` で既存の出力を保護します。単体配置では通常終了時の `Dispose` で確定します。ワーカーが停止するまで使用中のエンコーダーは破棄せず、管理接続では `Completion` で後始末の完了を追跡します。

## 関連ドキュメント・ソース

- **公開 SDK**: [カラーマネジメント対応 Writer を作る](../../sdk/guides/writer.md)
- **関連ソース**:
  - [FFmpegVideoFileWriterPlugin.cs](../../../src/YMM4ColorManagementPlugin/FileWriter/FFmpeg/FFmpegVideoFileWriterPlugin.cs)（同梱 Writer の入口）
  - [FfmpegWriterSession.Color.cs](../../../src/YMM4ColorManagementPlugin/FileWriter/FFmpeg/Execution/FfmpegWriterSession.Color.cs)（管理映像の受け取り）
  - [WriterServices.cs](../../../src/YMM4ColorManagementPlugin/Rendering/DirectX/Writers/WriterServices.cs)（設定の読み取りと D3D11 変換）
