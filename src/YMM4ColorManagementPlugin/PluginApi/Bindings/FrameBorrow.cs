using YMM4ColorManagementPlugin.PluginApi.Frames;
namespace YMM4ColorManagementPlugin.PluginApi.Bindings
{
    internal static class FrameBorrow
    {
        /// <summary>独立した保持参照を一つ取得します。Retain の前または途中でヘッダーが変わった場合は拒否します。
        /// ネイティブ資源の有効性と、対応する読取り許可を照合する責任は Rendering 側にあります。</summary>
        public static IColorFrame RetainExact(IColorFrame borrowed)
        {
            ArgumentNullException.ThrowIfNull(borrowed);
            var before = borrowed.Info ?? throw new InvalidOperationException("Missing frame header.");
            var retained = borrowed.Retain() ?? throw new InvalidOperationException("Retain returned no reference.");
            // 別名は独立した所有参照として扱えない。呼び出し元の借用参照をここで破棄しない。
            if (ReferenceEquals(borrowed, retained))
            {
                throw new InvalidOperationException("Retain must return an independent reference.");
            }

            try
            {
                if (!Matches(before, borrowed.Info) || !Matches(before, retained.Info))
                {
                    throw new InvalidOperationException("Frame header changed during Retain.");
                }

                return retained;
            }
            catch (Exception original)
            {
                try
                {
                    retained.Dispose();
                }
                catch (Exception cleanup) { throw new AggregateException(original, cleanup); }
                throw;
            }
        }
        internal static bool Matches(ColorFrameInfo a, ColorFrameInfo b)
        {
            if (ReferenceEquals(a, b))
            {
                return a is not null;
            }

            return MatchesValues(a, b);
        }

        private static bool MatchesValues(ColorFrameInfo a, ColorFrameInfo b) => ReferenceEquals(a.ColorOrNull, b.ColorOrNull) && a.IccColor == b.IccColor && a.PublishedColorOrigin == b.PublishedColorOrigin &&
            a.Frame == b.Frame && a.Binding == b.Binding &&
            a.RgbSemantics == b.RgbSemantics && a.Context == b.Context && a.Resource == b.Resource && a.Stage == b.Stage && a.Encoding == b.Encoding &&
            a.PixelEncoding.Equals(b.PixelEncoding) && a.PixelFormat == b.PixelFormat && a.Transport == b.Transport &&
            a.Precision == b.Precision && a.SurfaceFormat == b.SurfaceFormat && a.IsPremultiplied == b.IsPremultiplied &&
            a.SemanticBounds == b.SemanticBounds && a.DrawingBounds == b.DrawingBounds && a.LayoutBounds == b.LayoutBounds &&
            a.RasterBounds == b.RasterBounds && a.Storage == b.Storage && a.Provenance == b.Provenance && a.Effect == b.Effect &&
            a.Metadata.Count == b.Metadata.Count && a.Metadata.All(pair => b.Metadata.TryGetValue(pair.Key, out var value) && value == pair.Value);
    }
    /// <summary>一度だけ通知するための手順です。パイプラインがこのインスタンスへ通知を委ねます。
    /// 隔離と独立した GPU 完了確認は引き続き Rendering 側の各処理が担当します。</summary>
    internal sealed class FrameRetirementNotifications
    {
        private readonly Action retired;
        private readonly Action<CompletionUnknownReason> unknown;
        private readonly IRetirementHandoff handoff;
        private readonly object gate = new();
        private bool retiredSent, unknownSent;
        internal FrameRetirementNotifications(Action retired, Action<CompletionUnknownReason> unknown, IRetirementHandoff handoff)
        {
            ArgumentNullException.ThrowIfNull(retired);
            ArgumentNullException.ThrowIfNull(unknown);
            ArgumentNullException.ThrowIfNull(handoff);
            this.retired = retired;
            this.unknown = unknown;
            this.handoff = handoff;
        }
        internal void NotifyRetired()
        {
            lock (gate)
            {
                if (retiredSent || unknownSent)
                {
                    return;
                }

                retiredSent = true;
            }
            try
            {
                retired();
            }
            catch (Exception original)
            {
                try
                {
                    NotifyUnknown(CompletionUnknownReason.CallbackFault);
                }
                catch (Exception cleanup) { throw new AggregateException(original, cleanup); }
                throw;
            }
        }
        internal void NotifyUnknown(CompletionUnknownReason reason)
        {
            if (!Enum.IsDefined(reason))
            {
                throw new ArgumentOutOfRangeException(nameof(reason));
            }

            lock (gate)
            {
                if (unknownSent)
                {
                    return;
                }

                unknownSent = true;
            }
            Exception? failure = null;
            try
            {
                handoff.RequestHandoff();
            }
            catch (Exception error) { failure = error; }
            try
            {
                unknown(reason);
            }
            catch (Exception error) { failure = failure is null ? error : new AggregateException(failure, error); }
            if (failure is not null)
            {
                throw failure;
            }
        }
    }

}
