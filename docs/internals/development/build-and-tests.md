# Windows でのビルドと試験

ソースコードからプラグインをビルドし、Release 配布物の検証を行う手順です（配布済み `.ymme` を使うだけの場合は[インストール方法](../../user-guide/installation.md)を参照してください）。

## 前提環境

Windows x64 環境で次を用意してください（NuGet パッケージは初回ビルド時に自動復元されます）。

- [.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0)
- PowerShell 7（`pwsh`）
- Windows SDK
- [YMM4 Lite 4.58.0.0](https://github.com/manju-summoner/YukkuriMovieMaker4/releases/tag/v4.58.0.0)（リポジトリ外へ展開し、`YukkuriMovieMaker.dll` と `YukkuriMovieMaker.Plugin.dll` があるディレクトリを指定）

## ソリューションをビルドする

1. リポジトリのルートで PowerShell を開きます。
2. YMM4 の展開先を `YMM4DirPath` に設定し、Release 構成でビルドします（参照 DLL 名を連結するため末尾に `/` が必要です）。

```powershell
$ymm4Directory = Read-Host 'YMM4 Lite 4.58.0.0の展開先'
$env:YMM4DirPath = (Resolve-Path -LiteralPath $ymm4Directory).Path.Replace('\', '/').TrimEnd('/') + '/'
dotnet build YMM4ColorManagementPlugin.slnx -c Release "-p:YMM4DirPath=$env:YMM4DirPath" -p:SkipYmm4Copy=true -m:1
```

> [!TIP]
> 継続して同じパスを使う場合は、ルートの `Directory.Build.props.sample` を `Directory.Build.props` にコピーして `YMM4DirPath` を設定できます。コマンドラインの `-p:YMM4DirPath` はローカル設定より優先されます。

### ビルド時に動く補助ツールと生成物

- `tools/build/shaders/SourceShaderGenerator` は FFmpeg 動画入力、単体 CST、プレビュー、タイムライン背景用のシェーダーを生成します。CST の生成時に組み込みの色定義を検証します。
- `tools/build/shaders/FixedShaderGenerator` は共通グラフの色変換、固定のコピーと検査、単体 Writer の色変換、リサイズ、パッキング用のシェーダーをコンパイルします。生成したバイトコードは各配布 DLL に埋め込みます。
- `tools/build/tone-luts/ToneLutPacker` は YMM4 互換トーンマッピング（`Ymm4Hlg`、`Ymm4Pq`）の `.cube` から `.rgba16f` の LUT を生成し、`VideoEffect.ColorSpaceTransform` と `Rendering.DirectX.Runtime` に埋め込みます。
- 作業色への変換とプレビューの復号には [実行時にコンパイルする演算](../architecture/overview.md#シェーダーをコンパイルする時点)があります。Release 検査で、`Rendering.DirectX.Runtime` に埋め込んだ `TransferFunctions.hlsli` と `GraphTransfers.hlsli` が生成元と一致すること、廃止した作業色用バイトコードが配布 DLL に残っていないことを確認します。
- `tools/build/Write-PluginArtifactManifest.ps1` は全製品のビルド後に各 DLL と参照した SDK の名前、版、SHA-256 を記録します。同梱プラグイン 5 本のマニフェスト（スキーマ 4）には `pluginApi` と `renderingDirectX` の両方が必要です。
- **ビルド成果物**: 各プロジェクトの `bin/Release/` に出力されます（ここから `.ymme` を作成する手順は[配布物の作成と再検査](packaging-and-deployment.md)を参照）。
- **埋め込み ICC の再生成**: 製品に埋め込む BT.2020 リニア ICC の生成スクリプトは [generate_bt2020_linear_icc.py](../../../tools/asset-generation/generate_bt2020_linear_icc.py) にあります。Windows では `--lcms-library` で Little CMS ライブラリのパスを指定してください。確認用に実行する場合は、上書きを避けるため `--output` で一時出力先を指定してください。

## 定義を追加したときにシェーダーの増加を調べる

Release 検査で出力する `artifacts/test-runs/shader-inventory.json` には DLL ごとに埋め込んだシェーダーの名前、プロファイル、サイズ、SHA-256 が含まれます。実行時のコンパイル回数と GPU への登録回数は集計に含みません。次のコマンドは隔離コピーに固定ガンマの定義を 0、10、100 件追加してビルドし、同じ演算の定義を増やしても配布するバイトコードが変わらないことを検査します。

```powershell
./tools/verification/Test-ShaderDefinitionGrowth.ps1 -Ymm4Directory $env:YMM4DirPath
```

## Release ビルドと配布物を確認する

公開ツリーのルートで、上記のビルド後にコードスタイルと配布物を順に確認します。

```powershell
dotnet format style YMM4ColorManagementPlugin.slnx --verify-no-changes --no-restore
./tools/verification/Test-Release.ps1 -Ymm4Directory $env:YMM4DirPath
```

`Test-Release.ps1` が確認する範囲は次のとおりです。

1. ソリューションから製品 11 プロジェクトとビルド補助 3 プロジェクトを Release ビルドします。
2. `BuildVerification` を単独ビルドして実行します。公開型、YMM4 入口 10 型、参照方向、配布マニフェスト、必須リソース、日英の RESX 6 組を検査します。同梱プラグイン 5 本はそれぞれ公開 SDK 2 本だけを製品内で参照し、全製品に旧アダプターが残っていないことを確認します。ビルドと同じ `YMM4DirPath` の DLL を静的に読み取り、Harmony パッチ対象のシグネチャと、動的に解決する対象の起点も照合します。ゲートの出力は `artifacts/test-build/` に作成します。YMM4 の起動や GPU は不要です。
3. 一時ディレクトリに正常な `.ymme` と、`Core`・`Standalone`・`Managed` および動画入力、静止画入力、CST、[Writer](packaging-and-deployment.md#writer-の単体配置)、[Preview](packaging-and-deployment.md#preview-の単体配置) それぞれの単体配置を作成します。パッケージや配置のコピーを使い、各プラグインから中核への直接参照、必須 SDK・文書・リソースの欠損、余分なファイルやネストされた DLL、架空の非公開 URL、秘密鍵ヘッダー、絶対パス・UNC パス、Preview に埋め込んだ日本語リソース DLL 内のダミー値を拒否することを確かめます。混入を検出した作成先に配布物が残らないことも確認し、一時ファイルを削除します。

## Writer の実行試験

配布検査はホストへの接続やエンコードを実行しません。[同梱 Writer](../components/ffmpeg-writer.md) やホストの FFmpeg を変更した場合は、別途、通常の環境と分けた YMM4 で次の項目を確認します。実行試験用のプロジェクトや計測ツールは配布物に含まれません。

| 試験 | 確認すること |
| --- | --- |
| 配置と接続 | 管理構成と単体構成（公開 SDK 2 本と Writer）を別々に起動する。実際のロード先、SHA-256、MVID、ロードコンテキストを照合する。単体では中核 DLL を読み込まずに、標準 BGRA8 の映像出力と音声だけの出力をそれぞれ試す。 |
| 画素の整形 | 既知の RGB 値で黒・白・中立色・丸め境界を含む入力を作り、読み戻した各プレーンを CPU の期待値と照合する。P010 面への直接書き込みを使う場合は、標準入力用のバイト列とも比較する。 |
| 自動選択と出力 | [直接入力の条件](../components/ffmpeg-writer.md#同梱-writer-が映像を圧縮する経路)を満たす GPU とホストで、HEVC と AV1 のそれぞれで BT.709、PQ、HLG を試す。同じ実行ファイルの明示指定で stdin の対照を作り、実際の送信先を確認する。同一の FP32 入力で、圧縮前の P010 の Y・UV と復号映像を照合する。色タグ・HDR メタデータ、映像の時刻、音声の標本数と内容も検査する。 |
| 非対応条件と設定 | 単体、外部ジョブ、追加引数、異なる GPU、容量不足で経路を確認する。設定画面、旧設定、プリセット、外部 FFmpeg と CLI で指定を維持し、選択したエンコーダーが使えない場合は既存出力を変更しないことを確認する。 |
| 終了と返却 | 連続更新と再出力、映像送信・排出・HDR 追記・多重化での取消や失敗を試す。確定前の出力保全、ワーカーと子プロセスの停止、一時ファイルの削除、使用中の GPU 面を再利用しないことを確認する。 |
| 他の Writer との互換性 | [公開 SDK の Writer](../../sdk/guides/writer.md) では要求した色と借用期間、YMM4 の標準 Writer では BGRA8 の値を確認する。標準プレビューの構成でも出力を確認する。 |

直接入力が使えない環境では、通常経路での成功と直接入力の未確認を区別します。GPU の完了待ちは Fence と Event Query の両方を試し、空き容量が少ない場合は保持枚数を減らしても順序と画素が変わらないことを確認します。

## 関連ドキュメント

- [配布物の作成と再検査](packaging-and-deployment.md)
- [インストール方法（ユーザーガイド）](../../user-guide/installation.md)
