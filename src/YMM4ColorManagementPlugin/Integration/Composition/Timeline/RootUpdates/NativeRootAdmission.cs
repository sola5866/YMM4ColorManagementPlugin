using System.Runtime.CompilerServices;
using YukkuriMovieMaker.Player.Video;
using YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.TimelineUpdate;
using YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.VideoEffects;

namespace YMM4ColorManagementPlugin.Integration.Composition.Timeline.RootUpdates
{
    /// <summary>ネイティブで作成されたルートと、その初回利用との対応を保持します。フレームとプロジェクトの状態は別の所有者が管理します。
    /// 作成を観測していない既存ルートや、採用前に標準経路で使用したルートは、
    /// キャッシュ生成をフックで確認できていない世代のため、カラーマネジメント経路に切り替えません。</summary>
    internal sealed class NativeRootAdmission(EffectFactoryConnection factory)
    {
        private sealed class Birth
        {
            internal bool Eligible = true, Entering, Participated, Closed;
        }
        private readonly object gate = new(); private readonly ConditionalWeakTable<object, Birth> births = new();
        private static readonly object failureGate = new(); private static readonly HashSet<object> failed = [];
        private static readonly Type rootType = TimelineRootUpdateConnection.ResolveConstructor().DeclaringType!;
        internal void Created(object native)
        {
            if (native.GetType() != rootType || !factory.AreNativeCallSitesReady)
            {
                return;
            }

            lock (gate)
            {
                if (!factory.AreNativeCallSitesReady)
                {
                    return;
                }

                if (births.TryGetValue(native, out _))
                {
                    throw new InvalidOperationException("Native root birth is already observed.");
                }

                births.Add(native, new());
            }
        }
        internal void Close(object native)
        {
            lock (gate)
            {
                if (births.TryGetValue(native, out var birth))
                {
                    birth.Closed = true;
                }
            }
        }
        internal bool HasParticipated(object native)
        {
            lock (gate)
            {
                return births.TryGetValue(native, out var birth) && birth.Participated;
            }
        }
        internal bool SupportsReading(object native)
        {
            lock (gate)
            {
                return births.TryGetValue(native, out var birth) && birth.Eligible && !birth.Closed && factory.AreNativeCallSitesReady;
            }
        }
        internal INativeRootUpdateScope? Begin(object native, TimeSpan position, TimelineSourceUsage usage, Func<object, TimeSpan, TimelineSourceUsage, INativeRootUpdateScope?> begin)
        {
            Birth birth;
            lock (gate)
            {
                if (!births.TryGetValue(native, out birth!))
                {
                    return null;
                }

                if (birth.Entering)
                {
                    throw new InvalidOperationException("Native root admission reentered.");
                }

                if (!birth.Eligible)
                {
                    return null;
                }

                if (birth.Closed || !factory.AreNativeCallSitesReady)
                {
                    if (birth.Participated)
                    {
                        throw new InvalidOperationException("Participating native root creation/factory generation is unavailable.");
                    }

                    birth.Eligible = false;
                    return null;
                }
                birth.Entering = true;
            }
            INativeRootUpdateScope? scope = null;
            try
            {
                scope = begin(native, position, usage);
                lock (gate)
                {
                    if (birth.Closed || !factory.AreNativeCallSitesReady)
                    {
                        throw new InvalidOperationException("Native root creation/factory generation closed during admission.");
                    }

                    if (scope is null)
                    {
                        birth.Eligible = false;
                        return null;
                    }
                    birth.Participated = true;
                    var accepted = scope;
                    scope = null;
                    return accepted;
                }
            }
            catch (Exception primary)
            {
                if (scope is not null)
                {
                    var errors = new List<Exception> { primary };
                    try
                    {
                        scope.Fault(primary);
                    }
                    catch (Exception fault) { errors.Add(fault); }
                    try
                    {
                        scope.Dispose();
                    }
                    catch (Exception cleanup) { errors.Add(cleanup); lock (failureGate) { failed.Add(this); failed.Add(scope); } }
                    if (errors.Count > 1)
                    {
                        throw new AggregateException("Native root admission and borrowed return failed.", errors);
                    }
                }
                throw;
            }
            finally
            {
                lock (gate)
                {
                    birth.Entering = false;
                }
            }
        }
    }
}
