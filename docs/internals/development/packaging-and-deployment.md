# 配布物の作成と再検査

Release ビルドの成果物からユーザー配布用の `.ymme` パッケージを作成し、収録内容と非公開情報の混入を検査する手順です。

## ユーザー向けの `.ymme` を作成する

リポジトリのルートで次のコマンドを実行すると、Release ビルドと `.ymme` の作成・検査を一括で行います。

```powershell
./tools/packaging/build-ymme.ps1
```

YMM4 Lite の参照先には、`Directory.Build.props` または環境変数の `YMM4DirPath` を使います。展開先を直接指定する場合は `-Ymm4Directory` を付けます。[参照先の設定と前提環境](build-and-tests.md)

- **出力先**: `dist/YMM4ColorManagementPlugin.ymme`（`dist` は必要時に自動作成され、Git 管理対象外です）。
- **ビルド済みの DLL を梱包する場合**: `./tools/packaging/create-ymme.ps1` を実行します。別の場所に出力する場合は、このスクリプトの `-PackagePath` に既存ディレクトリ内の新しい `.ymme` パスを指定します。
- **置き換えタイミング**: 再作成時は自動検査に合格してから既存の配布物を置き換えます。

### 配布物の構成（13 ファイル）

ZIP の直下には次の 13 ファイルが収録されます。

- コンポーネント DLL 10 本（日本語リソースは各 DLL 内に格納。Preview と Integration はそれぞれ Harmony を格納し、同一ロードコンテキストで読み込んだ Harmony を共有）
- インストール画面用の `README.md`（編集元：[assets/README.md](../../../assets/README.md)）
- 製品の `LICENSE`
- [THIRD-PARTY-NOTICES.txt](../../../THIRD-PARTY-NOTICES.txt)

ビルド検証用のマニフェストは配布物には含めず、各プロジェクトの Release 出力に残ります。

### 作成時の自動検査と Harmony の検証

- **収録ファイル・機密・識別子チェック**: ZIP を読み直して 13 件のファイル名と SHA-256 を照合し、絶対パス・秘密鍵ヘッダー・Git コミット ID を検査します。コミット ID は製品 DLL と埋め込み DLL の情報バージョン・リビジョン用メタデータ属性から検出し、見つかった場合は該当 DLL を示して中止します。
- **Harmony バイナリの検証**: Preview と Integration の Harmony が、[THIRD-PARTY-NOTICES.txt](../../../THIRD-PARTY-NOTICES.txt) の対象バイナリと SHA-256 一致することを確認します（このバイナリの既知パスと上流コミット ID を含む所定の情報バージョンは許容）。Harmony を更新する際は、依存コードを第三者通知と照合したうえで検査用の値を更新してください。

### 既存の `.ymme` を再検査する

収録ファイル名を現行一覧と照合し、ZIP 内の文書・DLL・埋め込み DLL を再検査するには次のコマンドを実行します（別ファイルを指定する場合は `-PackagePath` を併用）。

```powershell
./tools/packaging/create-ymme.ps1 -VerifyOnly -RequireCurrentLayout
```

## 非公開情報の混入を確認する

非公開 URL など配布物から除外したい既知の値は、公開ツリー外の UTF-8 ファイルへ 1 行 1 件で記述し、作成・再検査の両方で `-PrivateValuesFile` に渡します。 一括コマンドにも同じ引数を指定できます。

- 照合は大文字・小文字を区別せず、UTF-8 と UTF-16LE の両方の文字列を対象に行います。
- 検出された場合は、検出の種類と対象ファイルを診断メッセージに表示します。

`./tools/verification/Test-Release.ps1` は、製品の Release ビルド後に `BuildVerification` を実行します。DLL の型と参照、埋め込みリソース、配布マニフェスト、日英の RESX を確認し、続いて架空の値を使って収録一覧と混入検査の規則を検証します。 [Release ビルドと配布物を確認する](build-and-tests.md#release-ビルドと配布物を確認する)

## 関連ドキュメント

- [インストール方法（ユーザーガイド）](../../user-guide/installation.md)
- [YMM4 公式のパッケージ化手順](https://manjubox.net/ymm4/faq/plugin/how_to_make/)
