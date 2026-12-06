using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.Color;
namespace YMM4ColorManagementPlugin.PluginApi.Preview
{
    /// <summary>排他的な表示所有者を準備する機能です。</summary>
    internal interface IColorManagedPreview
    {
        bool TryPrepare(IColorManagementHost host, PreviewOwnerActivation activation,
            out IPreparedColorPreview? owner, out string reason);
    }

    internal sealed class PreviewOwnerActivation
    {
        public PreviewOwnerActivation(long hostGeneration, long ownerGeneration,
            ICompositeFramePresenter presenter, ICompositionRefreshSource compositionRefresh,
            CancellationToken stopping)
        {
            if (hostGeneration <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(hostGeneration));
            }

            if (ownerGeneration <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(ownerGeneration));
            }

            HostGeneration = hostGeneration;
            OwnerGeneration = ownerGeneration;
            Presenter = presenter ?? throw new ArgumentNullException(nameof(presenter));
            CompositionRefresh = compositionRefresh ?? throw new ArgumentNullException(nameof(compositionRefresh));
            Stopping = stopping;
        }
        public long HostGeneration
        {
            get;
        }
        public long OwnerGeneration
        {
            get;
        }
        public ICompositeFramePresenter Presenter
        {
            get;
        }
        public ICompositionRefreshSource CompositionRefresh
        {
            get;
        }
        public CancellationToken Stopping
        {
            get;
        }
    }

    internal interface IPreparedColorPreview
    {
        bool Commit(out string reason);
        void Abort();
        void Revoke();
        Task Completion
        {
            get;
        }
        /// <summary>Commit 前に取得でき、Commit／Abort／Revoke まで待機する同一のタスクです。null は返しません。
        /// この値を読んでも片付けは始まりません。Isolated は CPU とコールバックの受付が閉じ、
        /// この起動で独立して所有するネイティブストレージがあることを示します。GPU 完了、ネイティブ資源の解放、
        /// 別の生成側の終了は別に確認します。この証明を待つ前に Revoke または Abort を呼びます。</summary>
        Task<PreviewOwnerTerminalResult> TerminalCompletion
        {
            get;
        }
        IPreviewSettingsService Settings
        {
            get;
        }
    }

    internal interface IPreviewSettingsService
    {
        PreviewToneMappingSnapshot GetToneMapping();
        bool TryUpdateToneMapping(PreviewToneMappingSettings settings, long expectedGeneration, out string reason);
    }

    /// <summary>表示所有者だけが使える、同じ中核の生存期間に紐付いたオプションの起動証明です。
    /// いずれかのプレーヤーを観測した後や、起動を証明できない場合は false です。</summary>
    internal interface IPreviewOwnerStartup
    {
        bool CanStartBeforeFirstPlayer
        {
            get;
        }
    }

    // 内部のネイティブ表示入力には、選択した所有者の既存の受付状態を使う。
    internal interface IPreviewNativeDrawAdmission
    {
        bool IsNativeDrawCurrent
        {
            get;
        }
        IDisposable? TryEnterNativeDraw();
    }

}
