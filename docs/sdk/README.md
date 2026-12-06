# YMM4 向け公開 SDK

SDK 1.0.0 を使うと、YMM4 の標準の生成・更新・描画・書き出しの流れの中で、同じ更新の画素と色情報を外部プラグインから扱えます。

## 参照する DLL

`.ymme` ファイルを ZIP として展開し、外部プラグインのプロジェクトから次の 2 つの DLL を参照してください。

| DLL | 含まれる公開型 |
| --- | --- |
| `YMM4ColorManagementPlugin.PluginApi.dll` | 数値の色定義、変換条件、画素形式、`ColorResult<T>`、更新 ID など |
| `YMM4ColorManagementPlugin.Rendering.DirectX.dll` | YMM4 の描画環境につなぐホスト・描画セッション・フレーム借用・Writer などの型 |

> [!NOTE]
> ビルド時に参照する YMM4 本体の DLL は、製品と同じ対応バージョンを使用してください。実行時は、対応するカラーマネジメントプラグイン本体と SDK が YMM4 に読み込まれている環境が必要です。

## ホストと描画環境につなぐ

外部プラグインから SDK を使う基本手順は次の 3 ステップです。

1. YMM4 のプラグイン一覧が公開された後で `ColorManagement.TryGetHost()` を呼び、ホストを取得します。
2. 取得した `IColorManagementHost` に、実際に使う `IGraphicsDevicesAndContext` を `TryBind(devices)` で渡して描画セッションを作ります。
3. 各メソッドが返す `ColorResult<T>` は `TryGet(out var value)` で取り出します。取得できない場合は `Status` と `Detail` で理由を確認します。

```csharp
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.Rendering.DirectX;

var hostResult = ColorManagement.TryGetHost();
if (!hostResult.TryGet(out var host))
{
    // hostResult.Status / hostResult.Detail で理由を確認し、標準経路へフォールバックする
    return;
}

// フレーム機能と共通変換機能の利用可否は個別に確認できる
var framesStatus = host.GetFeatureStatus(ColorFeature.Frames);
var transformsStatus = host.GetFeatureStatus(ColorFeature.Transforms);

var sessionResult = host.TryBind(devices);
if (!sessionResult.TryGet(out var session))
{
    return;
}

// 共通のカラースペース変換を使う場合
if (session.TryGetTransforms().TryGet(out var transforms))
{
    // transforms を使って変換を実行する
}
```

> [!IMPORTANT]
> `IColorGraphicsSession` は取得した描画スレッド専用です。描画デバイスやコンテキストが変わったときは、リーダーとセッションを作り直してください。

## 用途別ガイド

作りたいプラグインの種類に応じて、次のガイドを参照してください。

| 作りたいもの | ガイド |
| --- | --- |
| 静止画・動画を使うプロセッサ、ブラシ、タイムライン読取りツール | [フレームの取得と借用](guides/frame-access.md) |
| 図形、立ち絵、外部文字、場面切り替え | [生成画像に色情報を付ける](guides/generated-sources.md#生成画像と描画色の通知) |
| 色付き入力を処理する映像エフェクト | [外部の映像エフェクトで画素と色を渡す](guides/video-effects.md) |
| 画像のカラースペースを変換する処理 | [共通のカラースペース変換を使う](guides/color-transforms.md) |
| モニターに合わせて表示するプレビュー | [外部プレビューで描く](guides/preview.md) |
| 作業色またはプロジェクト出力色を受け取る Writer | [カラーマネジメント対応 Writer を作る](guides/writer.md) |

## 共通仕様（リファレンス）

- [色と画素の契約](reference/color-and-pixel-contract.md): カラースペース、輝度、画素形式、アルファ、値域、拡張符号値の定義
- [フレームの契約](reference/frame-contract.md): 更新 ID、所有権、借用期間、描画完了の条件

## 関連ドキュメント・ソース

- **公開型ソース**:
  - [ColorManagement.cs](../../src/YMM4ColorManagementPlugin/Rendering/DirectX/ColorManagement.cs)（ホストの公開型）
  - [ColorGraphicsSession.cs](../../src/YMM4ColorManagementPlugin/Rendering/DirectX/ColorGraphicsSession.cs)（描画セッションの公開型）
- **環境構築**:
  - [Windows でのビルドと試験](../internals/development/build-and-tests.md)（対応する YMM4 バージョンとビルド手順）
  - [インストール方法](../user-guide/installation.md)
