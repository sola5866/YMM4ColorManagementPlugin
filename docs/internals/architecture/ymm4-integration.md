# YMM4 の更新にカラーマネジメントを接続する

再生位置・使用するソース・エフェクトの順序を決めるのは YMM4 本体であり、プラグイン本体の `Integration` は選択されたインスタンスの生成・更新・描画に接続します。

この文書では、次の 2 つの用語を使います。

- **ホスト**: 色設定やフレームをコンポーネントへ渡すプラグイン本体側の窓口。
- **アダプター**: YMM4 が選んだ既存プラグインを、カラーマネジメントの呼び出しへ接続する部品。

## 起動から終了まで

| 時点 | YMM4 とプラグイン本体の受け渡し |
| --- | --- |
| プラグイン読込み | YMM4 が `ColorManagementPlugin` を生成する。プラグイン本体はプロジェクトモデル・保存処理・入力・タイムライン・描画・Writer の接続を準備し、Preview は `ILocalizePlugin.SetCulture` で一覧から対応機能と接続先を解決する。 |
| プロジェクトを開く | シーンとアイテムを所属プロジェクトへ対応付け、プロジェクトごとの色設定と定義を復元する（同じエフェクトでも配置場所に応じて渡す入力色が変わる）。 |
| ソースやプロセッサを作る | 確定済みの接続を使い、標準ファクトリーが選んだプラグイン・用途・対象プロジェクト設定に応じて経路を選ぶ。受付時には対象と利用中資源との対応を確認する。 |
| タイムラインを更新する | 対象・描画デバイス・今回の色設定を結び付け、素材の画像と色を受け、エフェクト列を通してタイムラインカラースペースで合成する。完成した更新を公開すると表示・出力から参照できる。 |
| 保存・終了 | 保存時は所属プロジェクトの設定を YMM4 のツール状態へ書き込む。終了開始時に新規受付を閉じ、受付済みの結果は有効な所有者へ渡す（破棄済みなら返却）。処理と GPU 利用の完了確認後に資源を解放する。 |

## 接続に参加する条件

プラグイン本体の読み込み時にカラーマネジメントパイプラインを作成します。対象プロジェクトがカラーマネジメントに参加している場合、生成時の動画入力方針で SDR・PQ・HLG を有効にします。個々のフレームが通るかどうかは、復号した画素形式・色情報の組み合わせ・不透明かどうかも含めて判定します（詳しくは[FFmpeg 動画入力](../components/ffmpeg-video-input.md)を参照）。

FFmpeg と WIC はファイルを開くときに選ばれた入力が公開契約を提供します。Preview は起動時に接続先を確定します。

- **標準経路へフォールバックする条件**: プラグイン本体がない、機能が無効、契約が対応外、または受付前に対象外と判明した場合。
- **準備中・起動失敗時**: 準備中は判断を保留し、起動失敗時は後始末の完了結果で経路を確定する。
- **受付後の失敗**: その処理のエラーとして返す（詳しくは[フレームと GPU 資源の寿命](frame-lifetime.md)を参照）。
- **共通変換の可否**: 入力・フレーム・表示の接続とは個別に判定する。

### 同梱機能の接続

同梱 FFmpeg Writer は設定画面と Writer の生成時に `ColorManagement.TryGetHost()` でホストを確認し、外部 Writer と同じ標準ファクトリーから参加します。

CST は標準の映像エフェクトプロセッサで公開 SDK に参加し、設定画面では[配置とプレビューの通知](../../sdk/guides/video-effects.md)を利用します。

動画・静止画では、標準ファクトリーが選んだプロバイダーの [公開入力契約](../../sdk/guides/frame-access.md#動画と静止画を発行する)を確認します。同じプロバイダーから素材情報と画素を受け取り、原画の検証と ICC 変換を中核で行います。

Preview は公開 SDK の `TryGetHost`、`TryBind`、`Attach` で接続します。共通変換の利用可否は、ホストの `GetFeatureStatus(ColorFeature.Transforms)` で取得します。

本体は YMM4 の公開入口を利用しつつ、標準描画の内部で観測する更新順・画像の対応・描画完了は内部フックから取得します。外部プラグイン向けの型付き接続は[公開 SDK のホスト接続](../../sdk/README.md#ホストと描画環境につなぐ)を参照してください。

- [共通変換の公開契約](../../sdk/guides/color-transforms.md) / [標準出力の遅延と終了通知](../../../src/YMM4ColorManagementPlugin/Rendering/DirectX/IColorTimelineUpdates.cs)

## YMM4 標準の処理順に合わせた実装

`Integration` は YMM4 が選んだソースとプロセッサを使い、各段で実際に渡る画像へ色を対応付けます。ここでいう「画像の確定」とは、描画グラフを指定の色・画素形式の面へ描き、後段が完成画素として扱えるようにする処理を指します（[タイムライン合成](timeline-composition.md)・[フレームと GPU 資源の寿命](frame-lifetime.md)も参照）。

### ソースとエフェクトの準備・更新

- **エフェクトの生成**: 通常のエフェクト列とトランジション分岐で、YMM4 が `IVideoEffect.CreateVideoEffect` を呼ぶ 2 箇所に接続します。YMM4 が選んだファクトリーを呼び、返されたプロセッサをその場で取り込むため、起動時の全アセンブリ走査や型ごとのパッチを省いています。外部エフェクトが内部で作るプロセッサはそのエフェクト自身が所有します（[EffectFactoryConnection.cs](../../../src/YMM4ColorManagementPlugin/Integration/Ymm4Connections/InternalHooks/VideoEffects/EffectFactoryConnection.cs)）。
- **標準の先読み**: `PrefetchResources` タスクで、入力色が sRGB と確定する標準字幕の復号計画とシェーダーソースを事前準備します。静止画・動画アイテムに対しても作業色・出力色の変換計画とコピー用バイトコードを事前準備します。配置白などの実効条件が一致すれば表示更新時に再利用します。前段の画素や色が必要なエフェクトは実際の画像を受ける更新時に実行します（[NativePrefetchPreparationConnection.cs](../../../src/YMM4ColorManagementPlugin/Integration/Ymm4Connections/InternalHooks/TimelineUpdate/NativePrefetchPreparationConnection.cs) / [NativeInputPreparation.cs](../../../src/YMM4ColorManagementPlugin/Integration/Composition/Timeline/NativeInputPreparation.cs)）。
- **同じ入力の再接続**: 標準と同様に、同じ Direct2D 画像への接続を処理器側で保持します。入力変更や `ClearInput` の後は接続し直し、カラーマネジメント対応の処理器には毎回の `Update` 前にその更新の `ColorContext` を渡します。この手順は同梱と外部の処理器に共通です。 [OrdinaryEffectProcessorAdapter.cs](../../../src/YMM4ColorManagementPlugin/Integration/VideoEffects/Adapters/OrdinaryEffectProcessorAdapter.cs)
- **同一更新の描画グラフ**: 標準の `ID2D1CommandList` 受け渡しに合わせ、親子合成・動画配置・管理エフェクト入力でグラフ受け渡し可否を共通判定します。同一更新で親が資源を保持でき、描画コンテキスト・画像の由来・範囲・実効色を確認できる場合にグラフを使います。色が異なればグラフへ必要な変換を組み込み、完成画素が必要な経路ではそこで画像を確定します。閉じたグラフを CST へ渡す場合も明示入力指定を反映し、実効入出力が同じ色で追加処理も不要なら余分な復号と再符号化を省きます（[NativeTimelineCompositionConnection.Graph.cs](../../../src/YMM4ColorManagementPlugin/Integration/Composition/Timeline/Graphs/NativeTimelineCompositionConnection.Graph.cs)）。
- **トランジションの前後シーン**: 前後を標準の `Parallel.ForEach` で更新し、各分岐へ別の描画コンテキストとカラーマネジメント受付・画像参照を渡します。合流後に前後の対応順を保って親が取り込み、対応トランジションへ作業色を通知します（[TransitionCompositionConnection.cs](../../../src/YMM4ColorManagementPlugin/Integration/Ymm4Connections/InternalHooks/TimelineUpdate/TransitionCompositionConnection.cs)）。

### プレビューと標準画像の取得

[ルート更新](../../../src/YMM4ColorManagementPlugin/Integration/Composition/Timeline/RootUpdates/NativeTimelineCompositionConnection.RootUpdate.cs)で、登録した利用者が対象ソースの標準画像を外側の描画開始前に取得できると保証したときだけ、[標準出力](../../../src/YMM4ColorManagementPlugin/Integration/Ymm4Connections/InternalHooks/TimelineOutput/NativeTimelineOutputConnection.cs)の生成を保留します。通常の `Attach` だけなら更新中に生成します。同じ更新の複数回の読取りには同じ画像を返します。

[Preview の描画フック](../../../src/YMM4ColorManagementPlugin/Preview/Ymm4Connections/InternalHooks/PlayerDraw/PreviewPlayerDrawHooks.cs)が、標準 `Draw` の入口で同じ更新の作業色を借ります。モニター条件に合わせて変換し、映像とオーバーレイの描画後に実際の `EndDraw` の結果を報告します。標準表示へ戻る場合は、外側の `BeginDraw` より前に `Output` を取得します。

管理構成では中核がプレーヤーとソースの破棄を監視し、登録した利用者へ終了を通知します。単体構成では Preview 自身が両方の破棄を監視します。表示を解除しても、引き受け済みの更新を標準表示に戻せるように、対象ソースの終了まで描画前の読取りを維持します。

- **標準の公開タイムライン画像 API**: `TimelineSourceAndDevices` がソースごとに描画コンテキストを持つ構造に合わせ、`Output`、`RenderD2D1Bitmap`、同じソースの更新・破棄をソース単位で同期します（共通ロックは登録確認と終了開始のみに使用）。これにより独立ソースの画像生成と GPU 完了待ちを重ねられます。描画条件は標準互換どおり、`Output` が透明背景、`RenderD2D1Bitmap` が黒背景です（[StandardTimelineImageConnection.cs](../../../src/YMM4ColorManagementPlugin/Integration/Ymm4Connections/InternalHooks/TimelineOutput/StandardTimelineImageConnection.cs)）。

### 静止画保存と動画書き出し

- **静止画とクリップボード**: 標準の `SaveImage` とクリップボードが使う最終 RGBA8 面へ、プロジェクト出力色を直接描きます。前乗算アルファ・96 DPI・同じ画素格子と標準の合成条件がそろう場合に適用し、従来と同じ 8bit 量子化後に透明または黒の背景へ重ねます。条件がそろわない場合は中間面を使います（[NativeSnapshotConnection.cs](../../../src/YMM4ColorManagementPlugin/Integration/Ymm4Connections/InternalHooks/FrameCapture/NativeSnapshotConnection.cs) / [DirectXStandardBgra8Submission.cs](../../../src/YMM4ColorManagementPlugin/Rendering/DirectX.Runtime/Frames/Presentation/DirectXStandardBgra8Submission.cs)）。
- **標準 Writer の最終面**: 同サイズ・前乗算アルファの BGRA8・96 DPI・変換や画素格子などの描画条件が一致する場合、プロジェクト出力色を Writer の最終面へ直接描き、中間 BGRA8 面への描画と再描画を各 1 回省きます。条件外では従来の中間面を使い、SDK の FP32 Writer にはその契約に従って渡します（[NativeWriterConnection.cs](../../../src/YMM4ColorManagementPlugin/Integration/Ymm4Connections/InternalHooks/FileWriter/NativeWriterConnection.cs) / [DirectXStandardBgra8Submission.cs](../../../src/YMM4ColorManagementPlugin/Rendering/DirectX.Runtime/Frames/Presentation/DirectXStandardBgra8Submission.cs)）。
- **標準 Writer の `WriteVideo(byte[])`**: 最終面への描画 → 読取り用面へのコピー → `Map(Read)` の順で処理します。描画参照を読み戻しまで保持し、`Map(Read)` 後に GPU 完了マーカーを確認してから資源を返します。GPU 画像や CPU 読取り面を直接渡す Writer、および SDK の FP32 Writer はそれぞれの完了条件に従います（[NativeWriterConnection.Readback.cs](../../../src/YMM4ColorManagementPlugin/Integration/Ymm4Connections/InternalHooks/FileWriter/NativeWriterConnection.Readback.cs)）。

### 動画書き出しの映像スレッドと完了待ち

YMM4 はフレームごとに映像と音声の処理を開始し、両方の `Task` を `Task.WaitAll` で待ってから次へ進みます。`Integration` は映像の呼び出し先と待ち合わせの対応を照合し、接続した書き出し操作の映像処理だけを専用スレッドに送ります。音声処理と待ち合わせは YMM4 が担当します。

1. 最初の映像処理で操作ごとに MTA スレッドを作り、以後のフレームでも同じスレッドを使います。各回の `ExecutionContext` を引き継ぎ、映像処理の完了または例外をその回の `Task` で返します。音声だけの操作では映像スレッドを作りません。
2. カラーマネジメント対応 Writer では、そのフレームのタイムライン更新に続けて同じスレッドで画像を取り込みます。YMM4 の `WriteVideo` が渡したビットマップと発行済みフレームの対応を照合し、Writer が指定した色の FP32 面を `WriteColorManagedVideo` の間だけ貸します。
3. ファイル作成の終了時は、失敗・取消の場合も実行中の映像処理が戻るのを待ち、映像スレッドを閉じます。CPU 側の受付終了を確認してから書き出し用の面のプールを解放します。呼び出し元に返す `Task` には、Writer の出力確定または中止、破棄後の `Completion` までの結果を反映します。

同梱 Writer が圧縮を別のワーカーへ送っても、YMM4 がフレームごとに待つ範囲は変わりません。コピーと圧縮で使う面の返却時点は[フレームと GPU 資源の寿命](frame-lifetime.md#書き出しで-gpu-面を再利用できる時点)を参照してください。

## カラーマネジメントのために加わる 4 つの処理

標準の YMM4 描画パイプラインに、次の 4 つの責務を追加して色管理を成立させています。

### 1. 入力とエフェクト出力の色を確定する

標準の `ID2D1Image` だけでは原色・伝達関数・白の輝度・アルファの意味を渡せません。選択されたソースの画素へ実際の色を対応付け、各エフェクトの出力へ引き継ぎます。背景はシーン設定で解釈し、背景・アイテム・子シーンを親のタイムライン色に合わせてから YMM4 の配置と合成順で重ねます（単色背景でも設定に応じた変換が必要です）。詳しくは[タイムライン合成](timeline-composition.md)と[色と画素の契約](../../sdk/reference/color-and-pixel-contract.md)を参照してください。

### 2. ルートの合成結果を描画グラフまたは RGBA32F 面で渡す

標準プレビューはルートのコマンドリストを BGRA8 表示面へ描きます。カラーマネジメントでタイムライン色の合成結果を確定する場合は RGBA32F 面に描き、ルートの範囲・原点・乗算済みアルファ・8bit では保持できない値を後段へ渡します。

Writer が `ProjectOutput` を要求し、同じ画素格子のまま変換できる場合は、ルートの描画グラフにプロジェクト出力色への変換をつなぎ、Writer に貸す RGBA32F 面へ直接描きます。変換をつなげない場合は、要求した色の画像を取得して実効色を照合してから描きます。

### 3. 利用先の色・形式へ変換する

モニター表示・プロジェクト出力・標準互換画像では、同じルート画像を異なる条件で使います。表示の色変換と提示面選択、公開 FP32 の実効色、標準出力の量子化、静止画の背景合成は各利用先の契約に従います。中間面の生成回数を減らす最適化を行う場合も、適用する色・丸め・アルファと合成順を維持します（[プレビューと配信用画素](../../sdk/reference/color-and-pixel-contract.md#プレビューと配信用画素)・[Writer ガイド](../../sdk/guides/writer.md)）。

### 4. 画像と描画資源の寿命を確認する

合成や色変換で参照する画像は、コマンド提出後も GPU が読み続けます。外部へ完成画素を渡すときは公開 API の完了状態を満たし、別キューでは依存関係の引き渡しまたは完了確認、CPU 読取りでは読める状態の確認を行います。待機を後ろへ移す場合も、再利用・破棄・失敗時回収は必ずその画像を使う GPU 処理の完了に合わせます（[フレームと GPU 資源の寿命](frame-lifetime.md)・[タイムラインを読む](../../sdk/guides/frame-access.md#タイムラインを読む)）。

## 実装の入口（ソース一覧）

| 調べる処理 | 担当とソース |
| --- | --- |
| ルート更新、親子の確定と破棄 | `TimelineUpdate/` フックから入り、`Composition/Timeline/RootUpdates/` でソースと実行スコープの寿命を照合。合成グラフ・背景・ブラシ面はそれぞれ `Graphs/`・`Background/`・`Brushes/` に配置。[TimelineRootUpdateConnection.cs](../../../src/YMM4ColorManagementPlugin/Integration/Ymm4Connections/InternalHooks/TimelineUpdate/TimelineRootUpdateConnection.cs) / [NativeTimelineCompositionConnection.cs](../../../src/YMM4ColorManagementPlugin/Integration/Composition/Timeline/NativeTimelineCompositionConnection.cs) |
| 素材の選択と読取り | `FileSourceAccess` が選択済みソースを照合し、合成側が受理済み読取りを終了まで追跡。動画ソースとキャッシュ照合はファイルソースフック側に配置。[FileSourceAccess.cs](../../../src/YMM4ColorManagementPlugin/Integration/Sources/FileReads/FileSourceAccess.cs) / [NativeVideoSourceBoundary.cs](../../../src/YMM4ColorManagementPlugin/Integration/Ymm4Connections/InternalHooks/FileSources/NativeVideoSourceBoundary.cs) |
| エフェクトの順序と経路 | [NativeEffectSequence.cs](../../../src/YMM4ColorManagementPlugin/Integration/VideoEffects/Sequences/NativeEffectSequence.cs) が YMM4 の実行順とグループ境界を読み取り、既存の処理器をエフェクトと位置で照合する。 |
| 標準表示と発行済みの画像 | 標準 `Output` 要求時に互換 BGRA8 を渡し、YMM4 の `Draw` が描画。公開 SDK からの取得は `UpdatedTimelineSourceAccess` が担当。[NativeTimelineOutputConnection.cs](../../../src/YMM4ColorManagementPlugin/Integration/Ymm4Connections/InternalHooks/TimelineOutput/NativeTimelineOutputConnection.cs) / [UpdatedTimelineSourceAccess.cs](../../../src/YMM4ColorManagementPlugin/Integration/Sources/TimelineReads/UpdatedTimelineSourceAccess.cs) |
| モニター向けの表示 | Preview 自身が標準 `Draw` の入口で同じ更新の FP32 画像を借り、変換と提示面の切替を実施。[PreviewPlayerDrawHooks.cs](../../../src/YMM4ColorManagementPlugin/Preview/Ymm4Connections/InternalHooks/PlayerDraw/PreviewPlayerDrawHooks.cs) / [NativePreviewTargetConnection.cs](../../../src/YMM4ColorManagementPlugin/Preview/Ymm4Connections/InternalHooks/RenderTargets/NativePreviewTargetConnection.cs) |
| Writer へのフレーム供給 | YMM4 の Writer フックから入り、`WriterNativeFacade` が実ビットマップを発行済みフレームと照合。[NativeWriterConnection.cs](../../../src/YMM4ColorManagementPlugin/Integration/Ymm4Connections/InternalHooks/FileWriter/NativeWriterConnection.cs) / [WriterNativeFacade.cs](../../../src/YMM4ColorManagementPlugin/Integration/FileWriter/FrameDelivery/WriterNativeFacade.cs) |
| 映像スレッドの起動と終了 | [NativeWriterConnection.VideoLoop.cs](../../../src/YMM4ColorManagementPlugin/Integration/Ymm4Connections/InternalHooks/FileWriter/NativeWriterConnection.VideoLoop.cs) が映像処理と待ち合わせを照合し、実行結果を YMM4 へ返す。 |
| ホスト起動・識別表・内部フック | 起動・組み立て・世代とオブジェクトの対応表は `Composition/`、`PrefetchResources`・プレーヤーの再処理や終了監視・静止画取得などへの接続は `Ymm4Connections/InternalHooks/` に配置。[ColorManagementPlugin.cs](../../../src/YMM4ColorManagementPlugin/Integration/ColorManagementPlugin.cs) / [HostProductComposition.cs](../../../src/YMM4ColorManagementPlugin/Integration/Composition/HostProductComposition.cs) / [HostObjectIdentityMap.cs](../../../src/YMM4ColorManagementPlugin/Integration/Composition/HostObjectIdentityMap.cs) / [InternalHooks](../../../src/YMM4ColorManagementPlugin/Integration/Ymm4Connections/InternalHooks) |
