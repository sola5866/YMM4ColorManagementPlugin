# 配布物の作成と再検査

Release ビルドの成果物からユーザー配布用の `.ymme` パッケージを作成し、収録内容と非公開情報の混入を検査する手順です。

## ユーザー向けの `.ymme` を作成する

リポジトリのルートで次のコマンドを実行すると、Release ビルドと `.ymme` の作成・検査を一括で行います。

```powershell
./tools/packaging/build-ymme.ps1
```

YMM4 Lite の参照先には、`Directory.Build.props` または環境変数の `YMM4DirPath` を使います。展開先を直接指定する場合は `-Ymm4Directory` を付けます。必要な SDK と参照先の設定は[ビルド手順](build-and-tests.md)で確認できます。

- **出力先**: `dist/YMM4ColorManagementPlugin.ymme`（`dist` は必要時に自動作成され、Git 管理対象外です）。
- **ビルド済みの DLL を梱包する場合**: `./tools/packaging/create-ymme.ps1` を実行します。別の場所に出力する場合は、このスクリプトの `-PackagePath` に既存ディレクトリ内の新しい `.ymme` パスを指定します。
- **置き換えタイミング**: 再作成時は自動検査に合格してから既存の配布物を置き換えます。

### 配布物の構成（14 ファイル）

ZIP の直下に次のファイルを収録します。

- [製品 DLL 11 本](../../../tools/packaging/PluginComponents.psd1)（公開 SDK 2 本、中核 4 本、同梱プラグイン 5 本）
- インストール画面用の `README.md`（編集元：[assets/README.md](../../../assets/README.md)）
- 製品の `LICENSE`
- [THIRD-PARTY-NOTICES.txt](../../../THIRD-PARTY-NOTICES.txt)

日本語リソースは対象 6 本（同梱プラグイン 5 本と `Integration`）の DLL 内に格納します。Preview と Integration はそれぞれ Harmony を格納し、同一ロードコンテキストで読み込んだ Harmony を共有します。ビルド検証用のマニフェストは各プロジェクトの Release 出力に残ります。

### 動画入力と静止画入力の単体配置

`copy-plugin-files.ps1` に `-Layout StandaloneVideo` または `-Layout StandaloneImage` を指定すると、該当する入力 DLL と公開 SDK 2 本を配置します。中核がない場合も YMM4 は標準の動画ソースと画像ビットマップを取得できます。

### CST の単体配置

次のコマンドで CST と公開 SDK 2 本を配置します。中核がない場合の入出力は sRGB・100 nit です。

~~~powershell
./tools/packaging/copy-plugin-files.ps1 -PluginDirectory ./artifacts/test-runs/cst -Layout StandaloneCst -ComponentDllsOnly
~~~

### Preview の単体配置

次のコマンドで Preview と公開 SDK 2 本を配置します。Harmony と日本語リソースは Preview に格納されています。中核がない場合は YMM4 の標準映像を使い、通常の SDR 表示で sRGB と確認できた映像にモニター ICC の補正を適用します。HDR・ACM が有効な画面では、標準映像を Windows の表示経路へ渡します。

~~~powershell
./tools/packaging/copy-plugin-files.ps1 -PluginDirectory ./artifacts/test-runs/preview -Layout StandalonePreview -ComponentDllsOnly
~~~

### Writer の単体配置

Release ビルド後、次のコマンドで新しいディレクトリに [Writer と SDK の 3 本](../../user-guide/installation.md#ffmpeg-出力だけを単体で使う場合)をそろえます。

```powershell
./tools/packaging/copy-plugin-files.ps1 -PluginDirectory ./artifacts/test-runs/writer -Layout StandaloneWriter -ComponentDllsOnly
```

`-Layout Standalone` は同梱プラグイン 5 本と公開 SDK 2 本、`-Layout Core` は中核 4 本と公開 SDK 2 本、`-Layout Managed` は中核を含む全製品を選びます。コピー前に、配置する各コンポーネント（中核および同梱プラグイン）がビルド時に参照した SDK の SHA-256 と配置対象を照合します。SDK のアセンブリ版が一致していても、ビルド時と異なる組み合わせは拒否します。

### Writer が使う FFmpeg

管理接続と単体配置で使う Writer は同じ `YMM4ColorManagementPlugin.FileWriter.FFmpeg.dll` です。[Writer 本体](../../../src/YMM4ColorManagementPlugin/FileWriter/FFmpeg/FFmpegVideoFileWriterPlugin.cs)が公開 SDK を介してホストに接続します。NVENC または AMF への直接入力で使う `FFmpeg.AutoGen` と `YukkuriMovieMaker.Interop.FFmpeg` は YMM4 側の DLL を参照します。

Writer 本体は YMM4 の `FFmpegResourceLocator` で既定の実行ファイルを解決します。単体配置でも YMM4 側の FFmpeg 機能が必要です。パッケージには `ffmpeg.exe`、ホストの相互運用 DLL、FFmpeg のネイティブ DLL、GPU ベンダーの DLL や検証用プログラムを追加しません。

管理接続で [NVENC または AMF の直接入力](../components/ffmpeg-writer.md#同梱-writer-が映像を圧縮する経路) を試すときは、構造体の配置や関数の呼び出し規約（ABI）が合うことを確認します。[FfmpegNativeRuntime](../../../src/YMM4ColorManagementPlugin/FileWriter/FFmpeg/Encoding/Native/FfmpegNativeRuntime.cs) が照合するのは次の項目です。

- YMM4 が選んだ実行ファイルの絶対パスと、`FFmpeg.AutoGen` のアセンブリバージョン 8.0.0.1。
- 同一ディレクトリから `avutil-60.dll`、`avcodec-62.dll`、`avformat-62.dll` と依存先の `swresample-6.dll` が各 1 本読み込まれていること。各 DLL の同一メジャー内で、使用する構造体の配置を確認した下限（順に 60.3.100、62.3.101、62.0.102、6.0.100）以上で、必要な関数が揃うこと。

ABI とロード元を確認した後、エンコーダーの D3D11 入力能力と、実際のデバイスで P010 面を初期化できるかを確認します。互換性を確認できない場合は、同じ実行ファイルと設定で標準入力を使います。ホストの参照を更新するときは、使用する構造体と関数を照合し、実際の [Writer の出力と資源返却](build-and-tests.md#writer-の実行試験) を確認してください。

### 作成時の自動検査と Harmony の検証

- ZIP を読み直して 14 件のファイル名と SHA-256 を照合し、製品 11 本の参照方向、絶対パス・秘密鍵ヘッダー・Git コミット ID を検査します。コミット ID は製品 DLL と埋め込み DLL の情報バージョン・リビジョン用メタデータ属性から検出し、見つかった場合は該当 DLL を示して中止します。
- **Harmony バイナリの検証**: Preview と Integration の Harmony が、[THIRD-PARTY-NOTICES.txt](../../../THIRD-PARTY-NOTICES.txt) の対象バイナリと SHA-256 一致することを確認します（このバイナリの既知パスと上流コミット ID を含む所定の情報バージョンは許容）。Harmony を更新する際は、依存コードを第三者通知と照合したうえで検査用の値を更新してください。

### 既存の `.ymme` を再検査する

収録ファイル名を現行一覧と照合し、ZIP 内の文書・DLL・埋め込み DLL を再検査するには次のコマンドを実行します（別ファイルを指定する場合は `-PackagePath` を併用）。

```powershell
./tools/packaging/create-ymme.ps1 -VerifyOnly
```

## 非公開情報の混入を確認する

非公開 URL など配布物から除外したい既知の値は、公開ツリー外の UTF-8 ファイルへ 1 行 1 件で記述し、作成・再検査の両方で `-PrivateValuesFile` に渡します。 一括コマンドにも同じ引数を指定できます。

- 照合は大文字・小文字を区別せず、UTF-8 と UTF-16LE の両方の文字列を対象に行います。
- 検出された場合は、検出の種類と対象ファイルを診断メッセージに表示します。

[Release 検査](build-and-tests.md#release-ビルドと配布物を確認する)では、製品のビルド後に `BuildVerification` を実行します。DLL の型と参照、埋め込みリソース、配布マニフェスト、日英の RESX を確認し、続いて架空の値を使って収録一覧と混入検査の規則を検証します。

## 関連ドキュメント

- [インストール方法（ユーザーガイド）](../../user-guide/installation.md)
- [YMM4 公式のパッケージ化手順](https://manjubox.net/ymm4/faq/plugin/how_to_make/)
