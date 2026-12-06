# WIC 静止画入力

WIC 入力は、PNG などの元画素と、その数値の意味を決める埋め込み ICC プロファイルを一回の読み込みで取得します。同じ RGB 値でも埋め込み原色が違えば合成時の RGB 値は変わり、透明度は色の解釈とは独立して引き継ぎます。

> [!NOTE]
> 管理原画に対応するビットマップが標準ファクトリーのキャッシュに残っている場合は、素材を開くときに標準面と原画を現在のファイルから取得し直します。すでに開いている画像は、その取得時の画素とプロファイルを保持します。

## ファイルを開いてから合成へ渡すまで

1. **接続の確定と読込み開始**: YMM4 が `IImageFileSourcePlugin` として WIC を選ぶと `CreateBitmap(devices, filePath)` が呼ばれます。WIC は起動時に `image-input` と ICC 変換の接続を個別に確定し、初回生成から使います（詳しくは[接続に参加する条件](../architecture/ymm4-integration.md#接続に参加する条件)を参照）。
2. **形式判定と原画取得**: ファイル先頭から読める形式かを判定します（対象外なら YMM4 が次候補を選択）。管理入力では接続先へ描画デバイスとパスを渡し、プラグイン本体が WIC 原画リーダーで寸法・チャンネル構成・元ビット深度・アルファ・サンプル値・ICC を同じ読み込みから取得します。その原画から標準 sRGB・BGRA8 ビットマップを作って `CreateBitmap` の戻り値とし、採用済みビットマップと原画を対応付けます。
3. **アイテム更新時の FP32 生成と色割り当て**: プラグイン本体は対応付けから合成用 FP32 画像を取得します（準備済みの面を再利用できる場合は再利用し、それ以外は保持原画から生成するため標準 BGRA8 への丸めが入りません）。色の割り当ては素材種別ごとに次のとおりです。
   - **対応する RGB ICC 付き画像**: 復号した符号値とプロファイルをそのままエフェクト列へ渡す。
   - **対応する CMYK ICC 付き画像**: K を含めて sRGB へ変換し、独立したアルファを適用する。
   - **ICC がない通常の RGB・グレー画像**: BT.709 原色・sRGB・相対白を割り当てる。
   - いずれも配置時に相対白をプロジェクトの SDR 基準白へ対応付け、その更新の画像と色をエフェクトへ渡します。
4. **エフェクト列から合成まで**:
   - RGB ICC は対応エフェクトへそのまま届きます。
   - ICC 非対応エフェクトの手前では sRGB へ変換し、ストレート RGB を 0〜1 に収めてからアルファを乗算します。
   - エフェクト列の末尾まで ICC が残った場合は、そのプロファイルからタイムラインカラースペースへ変換します。透過 PNG の縁でもアルファを引き継ぎ、下の動画が透けます（モニターの ICC は合成後のプレビューで適用します）。

## 標準入力と受付条件

- **プラグイン本体がない／標準経路の場合**: WIC 自身が原画を読み、対応する ICC を解釈して YMM4 用の標準ビットマップを作ります。
- **公開共通変換が無効な場合**: エフェクト列での RGB ICC 受け渡し自体は引き続き利用できます。公開画像リーダーが数値 RGB を必要とする場合は、読取り経路で埋め込み ICC を変換します。
- **YMM4 標準の WIC が選ばれた場合**: その標準ビットマップを使い、条件を満たす場合にプラグイン本体が対応する原画を取得します。

### 受け付ける ICC プロファイルと拒否条件

| 原画の形式 | WIC が受け付けるプロファイル |
| --- | --- |
| RGB | ICC v2／v4 の行列・TRC 型、ICC v2 の入力方向が `mft2` の LUT 型（XYZ／Lab PCS） |
| CMYK | ICC v2 の入力方向が `mft2` の LUT 型 |

> [!IMPORTANT]
> **「ICC がない RGB 画像」と「埋め込み ICC を取得できなかった画像」は明確に区別します。**  
> 取得できなかった画像、外部プロファイル指定、ICC のない CMYK、現在の検証器で扱えないプロファイルはすべて拒否対象です（欠損プロファイルを正常な sRGB として扱うと、後から入力誤りを特定できなくなるため）。

### 内部接続と公開 SDK の違い

原画リーダーおよび作成済み画像をファイル読取りへ渡す `IColorManagedImageFileRgbSource` は内部接続です。外部プラグインから標準画像ソースを読む場合は、公開 SDK の `TryAttachImage` を使ってください（対応原画を取得した場合も、リーダーが ICC を変換して数値 RGB を返します。詳しくは[静止画・動画を読む](../../sdk/guides/frame-access.md#静止画動画を読む)を参照）。

## 関連ソース

- [ImageInputConnection.cs](../../../src/YMM4ColorManagementPlugin/FileSource/WIC/Connection/ImageInputConnection.cs)（WIC の接続選択）
- [ImageColorInterpretation.cs](../../../src/YMM4ColorManagementPlugin/FileSource/WIC/Planning/ImageColorInterpretation.cs)（画像と ICC の受付条件）
- [DirectXImageFrameFactory.Original.cs](../../../src/YMM4ColorManagementPlugin/Rendering/DirectX/Frames/Acquisition/DirectXImageFrameFactory.Original.cs)（原画の出力色）
- [StockWicBitmapConnection.cs](../../../src/YMM4ColorManagementPlugin/Integration/Ymm4Connections/InternalHooks/FileSources/StockWicBitmapConnection.cs)（標準ビットマップと原画の対応付け）
- [SelectedOriginalImageSource.cs](../../../src/YMM4ColorManagementPlugin/Integration/Sources/FileInputs/SelectedOriginalImageSource.cs)（本体からの原画取得）
