using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.Rendering.DirectX;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Player.Video;

namespace YMM4ColorManagementPlugin.Preview.Presentation
{
    // タイムラインと描画コンテキストの組を保持し、同じデバイス世代の Update と Draw で再使用する。
    internal sealed class PreviewTimelineConnections(IColorManagementHost host) : IDisposable
    {
        internal sealed record Connection(IGraphicsDevicesAndContext Graphics, IColorGraphicsSession Session, IColorSourceOutput Output,
            IExternalColorDrawing DrawOutput) : IDisposable
        {
            public void Dispose()
            {
                try { Output.Dispose(); }
                finally { Session.Dispose(); }
            }
        }

        private readonly object gate = new();
        private readonly Dictionary<ITimelineSource, Connection> connections = new(ReferenceEqualityComparer.Instance);
        private bool closed;

        internal Connection? Get(ITimelineSource source, IGraphicsDevicesAndContext graphics)
        {
            lock (gate)
            {
                if (closed)
                {
                    return null;
                }

                if (connections.TryGetValue(source, out var current))
                {
                    var status = current.DrawOutput.CheckAccess();
                    if (status is ColorStatus.Busy or ColorStatus.WrongThread)
                    {
                        return null;
                    }

                    if (ReferenceEquals(current.Graphics, graphics) && status == ColorStatus.Success)
                    {
                        return current;
                    }

                    connections.Remove(source);
                    current.Dispose();
                }

                if (!host.TryBind(graphics).TryGet(out var session))
                {
                    return null;
                }

                var transferred = false;
                IColorSourceOutput? output = null;
                try
                {
                    if (!session.Attach(source).TryGet(out output) ||
                        output is not IExternalColorDrawing drawOutput)
                    {
                        return null;
                    }

                    current = new(graphics, session, output, drawOutput);
                    connections.Add(source, current);
                    transferred = true;
                    return current;
                }
                finally
                {
                    if (!transferred)
                    {
                        try { output?.Dispose(); }
                        finally { session.Dispose(); }
                    }
                }
            }
        }

        internal void Retire(ITimelineSource source)
        {
            lock (gate)
            {
                if (connections.Remove(source, out var current))
                {
                    current.Dispose();
                }
            }
        }

        public void Dispose()
        {
            lock (gate)
            {
                closed = true;
                foreach (var connection in connections.Values)
                {
                    connection.Dispose();
                }

                connections.Clear();
            }
        }
    }
}
