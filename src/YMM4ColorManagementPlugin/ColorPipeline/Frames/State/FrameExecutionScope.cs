using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.ColorPipeline.Frames.State
{
    /// <summary>合成が所有する一つのスコープスタックです。入れ子になった標準 Update は同じルートのトークンを借ります。
    /// 外側の操作を識別できない場合、内側の呼び出しでカラーマネジメントトークンを発行しません。</summary>
    internal sealed class FrameExecutionScope(FrameStateOwner owner)
    {
        private readonly AsyncLocal<Scope?> current = new();
        internal sealed record Scope(FrameExecutionToken? Token, FrameSourceHandle Source, Scope? Parent, int Thread)
        {
            internal bool Closed;
            internal int Children;
        }
        internal sealed class Handle
        {
            internal readonly FrameExecutionScope issuer;
            internal readonly Scope scope;
            private Handle(FrameExecutionScope issuer, Scope scope)
            {
                this.issuer = issuer;
                this.scope = scope;
            }
            internal FrameExecutionToken? Token => scope.Token;
            internal bool OwnsToken => scope.Parent is null;
            internal FrameExecutionToken? Complete() => issuer.Complete(this);
            internal static Handle Create(FrameExecutionScope issuer, FrameExecutionToken? token, FrameSourceHandle source)
                => new(issuer, new(token, source, issuer.current.Value, Environment.CurrentManagedThreadId));
        }
        internal Handle Begin(FrameSourceHandle source, string usage, long sequence, TimeSpan position, ExecutionContextStamp context)
        {
            owner.ValidateSource(source);
            var parent = current.Value;
            for (var inherited = parent; inherited is not null; inherited = inherited.Parent)
            {
                if (inherited.Closed)
                {
                    throw new InvalidOperationException("Inherited root scope has already closed.");
                }
            }

            if (parent is not null && parent.Thread != Environment.CurrentManagedThreadId)
            {
                parent.Token?.Fault("owner-correlation-fault");
                throw new InvalidOperationException("Inherited root scope belongs to another thread.");
            }
            var token = parent is null ? owner.BeginUpdate(source, usage, sequence, position, context) : parent.Token;
            if (parent is not null)
            {
                owner.BeginNestedUpdate(source, token);
            }

            if (parent is not null && token is not null && (FrameExecutionToken.ResolveDomain(usage) != token.Frame.Domain || source.Root != token.Frame.Root))
            {
                token.Fault("owner-correlation-fault");
            }

            var childCounted = false;
            try
            {
                var handle = Handle.Create(this, token, source);
                if (parent is not null)
                {
                    parent.Children = checked(parent.Children + 1);
                    childCounted = true;
                }
                current.Value = handle.scope;
                return handle;
            }
            catch
            {
                if (childCounted)
                {
                    parent!.Children--;
                }

                token?.Fault("scope-admission-failed");
                owner.EndUpdate(source, token);
                throw;
            }
        }
        internal bool TryGetCurrent(out FrameExecutionToken? token)
        {
            var scope = current.Value;
            token = scope?.Token;
            for (var inherited = scope; inherited is not null; inherited = inherited.Parent)
            {
                if (inherited.Closed)
                {
                    return false;
                }
            }

            return scope is not null && scope.Thread == Environment.CurrentManagedThreadId && token is not null;
        }
        internal FrameExecutionToken? Complete(Handle handle)
        {
            if (!ReferenceEquals(handle.issuer, this))
            {
                handle.Token?.Fault("owner-correlation-fault");
                return null;
            }
            var scope = handle.scope;
            if (scope.Closed)
            {
                // ExecutionContext がスコープを複製しても、ソースの Update は全体で一つの CPU 操作として扱う。
                // 複製側は自身のスタックだけを復元できるため、同じ CPU 操作を二度閉じずに済む。
                if (scope.Thread == Environment.CurrentManagedThreadId && ReferenceEquals(current.Value, scope))
                {
                    current.Value = scope.Parent;
                }

                return null;
            }
            if (scope.Thread != Environment.CurrentManagedThreadId || !ReferenceEquals(current.Value, scope) || scope.Children != 0)
            {
                scope.Token?.Fault("owner-correlation-fault");
                return null;
            }
            owner.EndUpdate(scope.Source, scope.Token);
            scope.Closed = true;
            if (scope.Parent is { } parent)
            {
                parent.Children--;
            }

            current.Value = scope.Parent;
            return scope.Parent is null ? scope.Token : null;
        }
    }
}
