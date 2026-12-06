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

- **シェーダー生成**: `tools/build/shaders/SourceShaderGenerator` が動画入力・CST 用のシェーダーを生成します。
- **マニフェスト出力**: 対象コンポーネントのビルド後、`tools/build/Write-PluginArtifactManifest.ps1` が DLL 情報を記録します。
- **ビルド成果物**: 各プロジェクトの `bin/Release/` に出力されます（ここから `.ymme` を作成する手順は[配布物の作成と再検査](packaging-and-deployment.md)を参照）。
- **埋め込み ICC の再生成**: 製品に埋め込む BT.2020 リニア ICC の生成スクリプトは [generate_bt2020_linear_icc.py](../../../tools/asset-generation/generate_bt2020_linear_icc.py) にあります。確認用に実行する場合は、上書きを避けるため `--output` で一時出力先を指定してください。

## Release ビルドと配布物を確認する

公開ツリーのルートから次のスクリプトを実行します。

```powershell
./tools/verification/Test-Release.ps1 -Ymm4Directory $env:YMM4DirPath
```

1. ソリューションから製品 10 プロジェクトとビルド補助 2 プロジェクトを Release ビルドします。
2. `BuildVerification` を単独ビルドして実行します。公開型と YMM4 入口 12 型、参照方向、配布マニフェスト、埋め込みアダプターと必須リソース、日英の RESX 6 組を検査します。ビルドと同じ `YMM4DirPath` の DLL を静的に読み取り、Harmony パッチ対象のシグネチャと、動的に解決する対象の起点も照合します。ゲートの出力は `artifacts/test-build/` に作成します。YMM4 の起動や GPU は不要です。
3. 一時ディレクトリに正常な `.ymme` とダミー情報を加えたコピーを作成して検査します。余分なファイル、架空の非公開 URL、秘密鍵ヘッダー、絶対パス、埋め込み DLL 内のダミー値を拒否し、混入を検出した作成先に配布物が残らないことを確認します。検査後に一時ファイルを削除します。

## 関連ドキュメント

- [配布物の作成と再検査](packaging-and-deployment.md)
- [インストール方法（ユーザーガイド）](../../user-guide/installation.md)
