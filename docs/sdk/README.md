# YMM4 向け公開 SDK

SDK 1.0.0 を使うと、YMM4 の標準の生成・更新・描画・書き出しの流れの中で、同じ更新の Direct2D 画像と色情報を外部プラグインから扱えます。

## 参照する DLL

`.ymme` ファイルを ZIP として展開し、外部プラグインのプロジェクトから次の 2 つの DLL を参照してください。

| DLL | ターゲット | 含まれる公開契約 |
| --- | --- | --- |
| `YMM4ColorManagementPlugin.PluginApi.dll` | `net11.0` | 色・画素の値、変換計画、結果と更新 ID |
| `YMM4ColorManagementPlugin.Rendering.DirectX.dll` | `net11.0-windows10.0.19041.0` | ホスト、描画セッション、グラフの借用と変換、YMM4 の標準入口に添えるインターフェース |

ビルドでは製品と同じ対応バージョンの YMM4 参照 DLL を使います。実行時は対応するカラーマネジメントプラグインと SDK を YMM4 が読み込みます。

## SDK の配置

単体動作を提供する場合は、プラグインと一緒に同じ配布物から取り出した SDK 2 本を配置します。中核の導入を前提にする場合は、中核と一緒に配置された SDK を参照できます。YMM4 の通常の読み込みに任せ、プラグインごとに独自のロードコンテキストへ SDK を読み込まないでください。

複数のフォルダーに SDK を配置する場合は、各 DLL の内容をそろえてください。バージョン番号が同じでも内容が異なるコピーがあると、中核は起動時に競合したパスをログに記録し、管理処理を開始しません。関連するプラグインの SDK を一緒に更新して YMM4 を再起動してください。

## ホストと描画環境につなぐ

1. YMM4 のプラグイン一覧が公開された後で `ColorManagement.TryGetHost()` を呼びます。
2. ホストの `TryBind(devices)` に、使用する `IGraphicsDevicesAndContext` を渡します。
3. `ColorResult<T>.TryGet` で結果を取得します。失敗の種類は `Status`、補足は `Detail` から確認できます。

```csharp
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.Rendering.DirectX;
using YukkuriMovieMaker.Commons;

public static class ColorConnection
{
    public static ColorResult<IColorGraphicsSession> Bind(IGraphicsDevicesAndContext devices)
    {
        var result = ColorManagement.TryGetHost();
        return result.TryGet(out var host)
            ? host.TryBind(devices)
            : ColorResult<IColorGraphicsSession>.FromStatus(result.Status, result.Detail);
    }
}
```

戻されたセッションは呼び出し側が所有します。ホストの `host.GetFeatureStatus(ColorFeature feature)` で機能ごとの利用可否を確認でき、色変換ノードは `session.Transforms.CreateGraphTransform()` で作成できます。利用を終えたら変換ノード、ソースへの接続、セッションの順に破棄します。デバイスやコンテキストを作り直した場合は、新しい描画環境で接続し直します。

## 用途別ガイド

| 作りたいもの | ガイド |
| --- | --- |
| 静止画・動画を使う処理、ブラシ、タイムライン読取りツール | [フレームの取得と借用](guides/frame-access.md) |
| 図形、立ち絵、外部文字、ブラシ、場面切り替え | [生成画像と描画色の通知](guides/generated-sources.md#生成画像と描画色の通知) |
| 色付き入力を処理する映像エフェクト | [外部の映像エフェクトで画素と色を渡す](guides/video-effects.md) |
| 画像のカラースペースを変換する処理 | [共通のカラースペース変換を使う](guides/color-transforms.md) |
| モニターに合わせて表示するプレビュー | [外部プレビューで描く](guides/preview.md) |
| 作業色またはプロジェクト出力色を受け取る Writer | [カラーマネジメント対応 Writer を作る](guides/writer.md) |

## 共通仕様（リファレンス）

- [色と画素の契約](reference/color-and-pixel-contract.md)
- [フレームの契約](reference/frame-contract.md)

## 関連ドキュメント・ソース

- [ホストの公開型](../../src/YMM4ColorManagementPlugin/Rendering/DirectX/ColorManagement.cs)
- [描画セッションの公開型](../../src/YMM4ColorManagementPlugin/Rendering/DirectX/IColorGraphicsSession.cs)
- [Windows でのビルドと試験](../internals/development/build-and-tests.md)
- [インストール方法](../user-guide/installation.md)
