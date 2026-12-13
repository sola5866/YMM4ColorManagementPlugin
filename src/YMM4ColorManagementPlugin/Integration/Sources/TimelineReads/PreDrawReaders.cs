using System.Diagnostics;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Player.Video;

namespace YMM4ColorManagementPlugin.Integration.Sources.TimelineReads
{
    // ホスト世代ごとに外側の描画ループの所有者を登録する。通常の Attach だけでは遅延しない。
    internal sealed class PreDrawReaders
    {
        private Registration? current;
        private bool closed;

        internal IDisposable Register(Func<ITimelineSource, IGraphicsDevicesAndContext, bool> prepare,
            Action<ITimelineSource> sourceClosing, Action<object> playerClosing, bool prepareLinearDecode = false)
        {
            ArgumentNullException.ThrowIfNull(prepare);
            ArgumentNullException.ThrowIfNull(sourceClosing);
            ArgumentNullException.ThrowIfNull(playerClosing);
            var registration = new Registration(this, prepare, sourceClosing, playerClosing, prepareLinearDecode);
            lock (this)
            {
                ObjectDisposedException.ThrowIf(closed, this);
                if (Interlocked.CompareExchange(ref current, registration, null) is not null)
                {
                    throw new InvalidOperationException("The external drawing loop already has an owner.");
                }
                return registration;
            }
        }

        internal void Close()
        {
            lock (this)
            {
                closed = true;
                Interlocked.Exchange(ref current, null);
            }
        }

        internal bool Prepare(object source, IGraphicsDevicesAndContext graphics, out bool prepareLinearDecode)
        {
            prepareLinearDecode = false;
            if (source is not ITimelineSource timeline || Volatile.Read(ref current) is not { } reader)
            {
                return false;
            }

            try
            {
                if (reader.Prepare(timeline, graphics) && ReferenceEquals(Volatile.Read(ref current), reader))
                {
                    prepareLinearDecode = reader.PrepareLinearDecode;
                    return true;
                }
            }
            catch (Exception failure)
            {
                // 外部利用者が準備できなくても標準出力はこの更新で確定する。
                Trace.TraceWarning("External reader preparation failed: {0}", failure);
            }
            return false;
        }

        internal void SourceClosing(object source)
        {
            if (source is ITimelineSource timeline)
            {
                try { Volatile.Read(ref current)?.SourceClosing(timeline); }
                catch (Exception failure) { Trace.TraceError("Source closing notification failed: {0}", failure); }
            }
        }

        internal void PlayerClosing(object player)
        {
            try { Volatile.Read(ref current)?.PlayerClosing(player); }
            catch (Exception failure) { Trace.TraceError("Player closing notification failed: {0}", failure); }
        }

        private sealed record Registration(PreDrawReaders Owner, Func<ITimelineSource, IGraphicsDevicesAndContext, bool> Prepare,
            Action<ITimelineSource> SourceClosing, Action<object> PlayerClosing, bool PrepareLinearDecode) : IDisposable
        {
            public void Dispose() => Interlocked.CompareExchange(ref Owner.current, null, this);
        }
    }
}
