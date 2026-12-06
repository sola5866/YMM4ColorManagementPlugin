using YMM4ColorManagementPlugin.PluginApi.Frames;
using System.Collections.Immutable;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.ColorPipeline.Projects
{
    internal interface IRenderPolicyScope : IDisposable
    {
    }

    /// <summary>合成が所有するスコープスタックです。同じストアの不変な値を借ります。
    /// 外側の操作の範囲を特定できないときは、内側のソースが編集中のプロジェクト設定を参照できないようにします。</summary>
    internal sealed class ProjectColorPolicyRenderScope(ProjectColorPolicyStore store)
    {
        private sealed record Frame(HostObjectId Source, HostObjectId? Member, ProjectColorSettings Settings,
            ProjectColorDefinitionOwner? Definitions, ProjectColorOperationSnapshot? Operation, bool OperationBoundary, Frame? Parent);
        private readonly AsyncLocal<Frame?> current = new();
        // 完了履歴は描画ごとに AsyncLocal を増やさず、実行コンテキストにつき一つにまとめる。
        // 弱参照で、呼び出し側が終了済みトークンを持つ間は再度閉じても処理を繰り返さないようにする。
        // 参照元がなくなったトークンと、それが保持する設定を生かし続けない。
        private readonly AsyncLocal<ClosedScopes?> closedScopes = new();
        private sealed record ClosedScopes(ImmutableHashSet<WeakReference<Scope>> Tokens, int UntilSweep);
        private readonly ProjectColorPolicyStore store = store ?? throw new ArgumentNullException(nameof(store));
        // 利用を受け付けたネイティブのタイムライン合成だけが有効化する。
        // 互換用のルートを供給する実装がない場合、公開側のモードを閉じたままにする。
        internal bool WorkingCompositionConnected
        {
            get; set;
        }

        internal IRenderPolicyScope BeginRender(HostObjectId source, HostObjectId member, ProjectColorOperationSnapshot? frozenOperation = null)
            => BeginRenderCore(source, member, frozenOperation, null);
        // ネイティブの CPU 操作が渡す設定は、外側で設定を所有する操作がない場合にだけ使う。
        // 書き出しで確定した設定や、操作を特定できないときの拒否を優先する。
        internal IRenderPolicyScope BeginRenderWithFallback(HostObjectId source, HostObjectId member, ProjectColorOperationSnapshot fallbackOperation)
            => BeginRenderCore(source, member, null, fallbackOperation);
        private IRenderPolicyScope BeginRenderCore(HostObjectId source, HostObjectId member, ProjectColorOperationSnapshot? frozenOperation, ProjectColorOperationSnapshot? fallbackOperation)
        {
            Validate(source);
            if (!member.IsValid || member.HostGeneration != source.HostGeneration)
            {
                throw new ArgumentException("Invalid render member.", nameof(member));
            }

            var parent = current.Value;
            var operation = frozenOperation ?? parent?.Operation;
            if (operation is null && parent?.OperationBoundary != true)
            {
                operation = fallbackOperation;
            }

            RequireOrigin(operation);
            ProjectColorSettings settings;
            ProjectColorDefinitionOwner? definitions = null;
            if (operation is not null)
            {
                if (!operation.Contains(member))
                {
                    throw new InvalidOperationException("Render scope does not match the frozen Project operation.");
                }

                settings = operation.CaptureRenderSettings();
                definitions = operation.Owner;
            }
            else if (parent?.OperationBoundary == true)
            {
                settings = ProjectColorSettingsNormalizer.Clone(parent.Settings);
            }
            else if (store.TryCapture(member, out var captured, out var owner))
            {
                settings = captured;
                definitions = owner;
            }
            else
            {
                settings = store.CaptureDefaults();
            }

            if (!WorkingCompositionConnected)
            {
                throw new NotSupportedException("preserve-input-rgb-rendering-not-connected");
            }

            return Push(new(source, member, settings, definitions, operation, parent?.OperationBoundary == true, parent));
        }
        internal IRenderPolicyScope BeginOperationBoundary(HostObjectId source, ProjectColorOperationSnapshot? frozenOperation,
            ProjectColorSettings fallback)
        {
            Validate(source);
            ArgumentNullException.ThrowIfNull(fallback);
            RequireOrigin(frozenOperation);
            if (frozenOperation is not null && frozenOperation.Root.HostGeneration != source.HostGeneration)
            {
                throw new ArgumentException("Foreign operation generation.", nameof(frozenOperation));
            }

            var settings = frozenOperation?.CaptureRenderSettings() ?? ProjectColorSettingsNormalizer.Normalize(ProjectColorSettingsNormalizer.Clone(fallback));
            if (!WorkingCompositionConnected)
            {
                throw new NotSupportedException("preserve-input-rgb-rendering-not-connected");
            }

            return Push(new(source, frozenOperation?.Root, settings,
                frozenOperation?.Owner, frozenOperation, true, current.Value));
        }
        private IRenderPolicyScope Push(Frame frame)
        {
            var token = new Scope(this, frame); // スタックの先頭を更新する前に、対応するトークンの生成を済ませる。
            current.Value = frame;
            return token;
        }
        internal bool TryGetSettings(out ProjectColorSettings settings)
        {
            var frame = current.Value;
            settings = frame is not null ? ProjectColorSettingsNormalizer.Clone(frame.Settings) : null!;
            return frame is not null;
        }
        internal bool TryGetExact(HostObjectId source, out ProjectColorSettings settings, out HostObjectId member)
        {
            var frame = current.Value;
            settings = null!;
            member = default;
            if (frame is null || frame.Source != source || frame.Member is not { } exact || !TryGetDefinitions(out _))
            {
                return false;
            }

            settings = ProjectColorSettingsNormalizer.Clone(frame.Settings);
            member = exact;
            return true;
        }
        internal bool TryGetDefinitions(out ProjectColorDefinitionSnapshot definitions)
        {
            var frame = current.Value;
            definitions = null!;
            if (frame?.Member is null || frame.Definitions is null || (frame.OperationBoundary && frame.Operation is null))
            {
                return false;
            }

            definitions = frame.Definitions.Snapshot;
            return true;
        }
        internal bool TryGetDefinitionOwner(out ProjectColorDefinitionOwner owner)
        {
            owner = null!;
            if (!TryGetDefinitions(out _))
            {
                return false;
            }

            owner = current.Value!.Definitions!;
            return true;
        }
        internal bool TryGetOperation(out ProjectColorOperationSnapshot operation)
        {
            operation = current.Value?.Operation!;
            return operation is not null;
        }
        private static void Validate(HostObjectId source)
        {
            if (!source.IsValid)
            {
                throw new ArgumentException("Invalid render source.", nameof(source));
            }
        }
        private void RequireOrigin(ProjectColorOperationSnapshot? operation)
        {
            if (operation is not null && !ReferenceEquals(operation.Origin, store))
            {
                throw new InvalidOperationException("Render operation belongs to another policy store.");
            }
        }
        private sealed class Scope : IRenderPolicyScope
        {
            private readonly ProjectColorPolicyRenderScope stack;
            private readonly Frame frame;
            private readonly WeakReference<Scope> identity;
            internal Scope(ProjectColorPolicyRenderScope stack, Frame frame)
            {
                this.stack = stack;
                this.frame = frame;
                identity = new(this);
            }
            public void Dispose()
            {
                var closed = stack.closedScopes.Value;
                if (closed?.Tokens.Contains(identity) == true)
                {
                    return;
                }

                if (!ReferenceEquals(stack.current.Value, frame))
                {
                    throw new InvalidOperationException("Render scope completion is out of order.");
                }
                // トークンは継承先の複数の実行コンテキストから並行して閉じられることがある。
                // 同じ識別子を使い、変更可能な終了状態はコンテキストごとに保持する。
                var tokens = closed?.Tokens ?? ImmutableHashSet<WeakReference<Scope>>.Empty;
                var untilSweep = closed?.UntilSweep ?? 64;
                if (--untilSweep == 0)
                {
                    foreach (var entry in tokens)
                    {
                        if (!entry.TryGetTarget(out _))
                        {
                            tokens = tokens.Remove(entry);
                        }
                    }

                    untilSweep = 64;
                }
                var next = new ClosedScopes(tokens.Add(identity), untilSweep);
                stack.current.Value = frame.Parent;
                stack.closedScopes.Value = next;
            }
        }
    }
}
