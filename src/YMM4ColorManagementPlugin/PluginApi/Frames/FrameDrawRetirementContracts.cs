using YMM4ColorManagementPlugin.PluginApi.Bindings;
using YMM4ColorManagementPlugin.PluginApi.Frames;
namespace YMM4ColorManagementPlugin.PluginApi.Frames
{
    /// <summary>パイプラインが発行する、所有権を移さない同期のルート読取り権限です。発行元は
    /// 所持者、読取り側、セット、トークン、スレッド、現在の受付状態を照合します。Retain や Info からは発行できません。
    /// 元の CPU 読取りが終わると無効になります。GPU 完了を確認する証明には使えません。</summary>
    internal interface IFrameDrawReadAuthority : IFrameNativeReadAuthority
    {
    }

    /// <summary>呼び出し元の該当 CPU 読取りの間だけ、消費側が同期で借用します。Update の出力がゼロの場合もルートが必要です。
    /// 確定した情報だけではネイティブ資源の有効性や GPU 完了は分かりません。
    /// Rendering は資源を検証し、独立した保持参照をすべて取得してから戻ります。</summary>
    internal sealed class FrameDrawBatch
    {
        internal const int MaximumOutputs = FrameUpdateBatch.MaximumOutputs;
        private FrameDrawBatch(FrameStamp frame, ExecutionContextStamp context, IColorFrame root, ColorFrameInfo header, FrameDrawReference[] outputs, IFrameDrawReadAuthority authority, bool selectedItem)
        {
            Frame = frame;
            Context = context;
            Root = root;
            RootHeader = header;
            Outputs = Array.AsReadOnly(outputs);
            ReadAuthority = authority;
            SelectedItem = selectedItem;
        }
        internal FrameStamp Frame
        {
            get;
        }
        internal ExecutionContextStamp Context
        {
            get;
        }
        internal IColorFrame Root
        {
            get;
        }
        internal ColorFrameInfo RootHeader
        {
            get;
        }
        internal IReadOnlyList<FrameDrawReference> Outputs
        {
            get;
        }
        internal IFrameDrawReadAuthority ReadAuthority
        {
            get;
        }
        internal bool SelectedItem
        {
            get;
        }
        internal static bool AdmitsRootStage(ColorFrameInfo header, bool selectedItem)
            => !selectedItem && header.Stage == FrameStage.CanonicalWorking ||
                header.Stage == (selectedItem ? FrameStage.ProcessedRgb : FrameStage.WorkingRgb) &&
                header.PixelFormat == PixelFormat.Rgba32Float && header.Precision == DrawPrecision.Float32 && header.RgbSemantics is not null;
        /// <summary>取得済みの同期借用に対し、所有権だけを再確認します。ファクトリーが対応する参照を所有している間に
        /// 供給側が受付を終了する場合もあります。この確認では新しい評価権限を得られません。
        /// 出力の読取り許可がすでに無効なら、取得結果は未検証のままです。</summary>
        internal void RevalidateBorrowedFacts()
        {
            if (ReadAuthority.Frame != Frame || ReadAuthority.Context != Context || !FrameBorrow.Matches(RootHeader, Root.Info))
            {
                throw new InvalidOperationException("Draw ownership facts changed after capture.");
            }

            foreach (var value in Outputs)
            {
                if (!FrameBorrow.Matches(value.Info, value.Output.Info) || !ReferenceEquals(value.Output.Use, value.Owner))
                {
                    throw new InvalidOperationException("Draw output ownership changed after capture.");
                }
            }

            foreach (var value in Outputs)
            {
                if (!value.Owner.IsReadTicketOpen(value.Ticket))
                {
                    throw new InvalidOperationException("Draw output ticket closed after capture.");
                }
            }
        }
        internal static FrameDrawBatch Capture(FrameStamp frame, ExecutionContextStamp context, IColorFrame borrowedRoot,
            IReadOnlyList<(ITransformOutputLease Output, IFrameReadTicket Ticket)> borrowedOutputs, IFrameDrawReadAuthority authority, bool selectedItem = false)
        {
            ArgumentNullException.ThrowIfNull(borrowedRoot);
            ArgumentNullException.ThrowIfNull(borrowedOutputs);
            ArgumentNullException.ThrowIfNull(authority);
            if (!frame.IsValid || !context.IsValid)
            {
                throw new ArgumentException("Invalid draw identity.");
            }

            if (authority.Frame != frame || authority.Context != context || !authority.IsCurrent)
            {
                throw new InvalidOperationException("Draw requires the exact current root CPU read.");
            }

            var inputs = borrowedOutputs.ToArray();
            if (inputs.Length > MaximumOutputs)
            {
                throw new ArgumentException("Draw output count exceeded.");
            }

            var rootHeader = borrowedRoot.Info ?? throw new InvalidOperationException("Missing draw root header.");
            if (rootHeader.Frame != frame || rootHeader.Context != context || !AdmitsRootStage(rootHeader, selectedItem))
            {
                throw new InvalidOperationException("Draw root differs from the exact RGB frame required by this read.");
            }

            var outputs = new FrameDrawReference[inputs.Length];
            var uses = new HashSet<IFrameUse>(ReferenceEqualityComparer.Instance);
            for (var i = 0; i < inputs.Length; i++)
            {
                var (output, ticket) = inputs[i];
                ArgumentNullException.ThrowIfNull(output);
                ArgumentNullException.ThrowIfNull(ticket);
                if (output.Use is not IFrameUseOwner owner || owner.Frame != frame || owner.Context != context
                    || ticket.Frame != frame || ticket.Context != context || !owner.IsReadTicketOpen(ticket))
                {
                    throw new InvalidOperationException("Draw requires an exact open published owner ticket.");
                }

                var header = output.Info ?? throw new InvalidOperationException("Missing draw output header.");
                if (header.Frame != frame || header.Context != context || !uses.Add(owner))
                {
                    throw new InvalidOperationException("Draw output identity differs or repeats its lifetime owner.");
                }

                if (!FrameBorrow.Matches(header, output.Info) || !ReferenceEquals(output.Use, owner))
                {
                    throw new InvalidOperationException("Draw facts changed during capture.");
                }

                outputs[i] = new(output, ticket, header, owner);
            }
            if (!FrameBorrow.Matches(rootHeader, borrowedRoot.Info))
            {
                throw new InvalidOperationException("Draw root changed during capture.");
            }
            // 最後にルートの getter を呼ぶと、それ以前の供給側の状態も変わり得る。キャッシュ済みの出力情報を再確認してから
            // 読取り許可だけを最終確認し、それ以降は供給側のリースの getter を呼び出さない。
            foreach (var output in outputs)
            {
                if (!FrameBorrow.Matches(output.Info, output.Output.Info) || !ReferenceEquals(output.Output.Use, output.Owner))
                {
                    throw new InvalidOperationException("Draw output changed during final root capture.");
                }
            }

            if (authority.Frame != frame || authority.Context != context || !authority.IsCurrent)
            {
                throw new InvalidOperationException("Draw root read closed during capture.");
            }

            foreach (var output in outputs)
            {
                if (!output.Owner.IsReadTicketOpen(output.Ticket))
                {
                    throw new InvalidOperationException("Draw ticket closed during capture.");
                }
            }

            return new(frame, context, borrowedRoot, rootHeader, outputs, authority, selectedItem);
        }
    }
    internal sealed record FrameDrawReference(ITransformOutputLease Output, IFrameReadTicket Ticket, ColorFrameInfo Info, IFrameUseOwner Owner);

    /// <summary>Rendering が実装し、ホストが渡します。借用期間は同期の Create が戻るまでです。
    /// ルート・出力のネイティブ資源と上流の所有権を独立して保持し、キャッシュした情報と対応する読取り許可を再検証します。
    /// 失敗時は取得した参照を片付けるか安全に引き渡します。呼び出し元の借用は引き取りません。</summary>
    internal interface IFrameDrawRetirementFactory
    {
        IFrameDrawRetirement Create(FrameDrawBatch borrowed);
    }

    /// <summary>消費側の一回の描画が使うルートと入力の所有権です。Update のキュー進行位置とは別に扱います。
    /// 出力がゼロの場合も、マーカーの登録が受理された後、対応するクエリで実際に完了を確認してから ReportCompleted を成功にします。
    /// 完了不明の場合は受付を閉じ、ネイティブ状態を隔離します。閉鎖や引き渡しのタスクが失敗または
    /// キャンセルされた場合は、参照の解放や通常経路での再利用を行えません。</summary>
    internal interface IFrameDrawRetirement : ICompositeFrameGpuUse, IRetirementHandoff, IDisposable
    {
        FrameStamp Frame
        {
            get;
        }
        ExecutionContextStamp Context
        {
            get;
        }
        /// <summary>対応する EndDraw 後に、所有者のスレッドから呼びます。成功は登録の受理を表します。
        /// 繰り返し呼び出しても確定済みのキュー進行位置は変わりません。コンテキスト、デバイス、スレッドが違えば証明は成立しません。</summary>
        CompositeFrameStatus EnqueueCompletionMarker(ExecutionContextStamp exactContext);
        // ReportCompletionUnknown と RequestHandoff は、同じ一方向の所有権引き渡しを開始する。
        // 完了の証明前に Dispose した場合は完了不明として扱う。通常のプール返却や上流の Dispose は行わない。
    }
}
