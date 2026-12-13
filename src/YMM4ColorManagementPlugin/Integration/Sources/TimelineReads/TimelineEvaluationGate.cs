using System.Runtime.CompilerServices;

namespace YMM4ColorManagementPlugin.Integration.Sources.TimelineReads
{
    // 公開ラッパーと内部タイムラインは同じ出力を指すため、内部ソースを単位に評価と変更を直列化する。
    internal sealed class TimelineEvaluationGate
    {
        private static readonly ConditionalWeakTable<object, TimelineEvaluationGate> sources = new();
        [ThreadStatic] private static int evaluations;

        private int changes;

        internal static TimelineEvaluationGate For(object source) => sources.GetValue(source, static _ => new());

        internal IDisposable? TryEnterRead()
        {
            if (!Monitor.TryEnter(this))
            {
                return null;
            }

            if (changes != 0)
            {
                Monitor.Exit(this);
                return null;
            }

            evaluations++;
            return new Scope(this, changing: false);
        }

        internal IDisposable? EnterStandardRead()
        {
            if (evaluations == 0)
            {
                Monitor.Enter(this);
            }
            else if (!Monitor.TryEnter(this))
            {
                // 親の Update が子を待っている可能性があるため、子のコールバックから別の変更を待たない。
                throw new InvalidOperationException("The standard timeline image is in use by another operation.");
            }

            if (changes == 0)
            {
                evaluations++;
                return new Scope(this, changing: false);
            }

            Monitor.Exit(this);
            return null;
        }

        internal IDisposable EnterChange()
        {
            // Monitor の再入だけでは同じスレッドで旧グラフを変更できてしまう。
            if (evaluations != 0)
            {
                throw new InvalidOperationException("A timeline cannot change inside a managed output evaluation.");
            }

            Monitor.Enter(this);
            changes++;
            return new Scope(this, changing: true);
        }

        private sealed class Scope(TimelineEvaluationGate owner, bool changing) : IDisposable
        {
            public void Dispose()
            {
                if (changing)
                {
                    owner.changes--;
                }
                else
                {
                    evaluations--;
                }

                Monitor.Exit(owner);
            }
        }
    }
}
