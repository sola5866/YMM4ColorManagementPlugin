using YMM4ColorManagementPlugin.Integration.Composition;
using System.Collections;
using System.Linq.Expressions;
using System.Reflection;
using YMM4ColorManagementPlugin.Integration.VideoEffects.Adapters;
using YukkuriMovieMaker.Plugin.Effects;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Project.Items;
using YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.VideoEffects;
using YMM4ColorManagementPlugin.PluginApi.Frames;

namespace YMM4ColorManagementPlugin.Integration.VideoEffects.Sequences
{
    /// <summary>ネイティブのコールバック中に、YMM4 が実行するエフェクトの実際の順序を観測します。
    /// 処理器やセッションは所有せず、横取りした Update の外では処理権限を発行しません。</summary>
    internal sealed class NativeEffectSequence : IDisposable
    {
        internal sealed record Entry(IItem TimeSource, IVideoEffect Effect, int GroupIndex, int GroupCount)
        {
            internal bool IsNonCompositeGroup { get; } = TimeSource is GroupItem { IsComposite: false };
        }
        private static readonly Type listType = EffectedSourceInputConnection.ResolveTarget().GetParameters()[4].ParameterType;
        private static readonly Type pairType = listType.GetGenericArguments()[0];
        private static readonly PropertyInfo time = Property("TimeSource", typeof(IItem)), effect = Property("EffectItem", typeof(IVideoEffect)), index = Property("GroupIndex", typeof(int)), count = Property("GroupCount", typeof(int));
        private static readonly Func<object, IItem> readTime = Getter<IItem>(time);
        private static readonly Func<object, IVideoEffect> readEffect = Getter<IVideoEffect>(effect);
        private static readonly Func<object, int> readIndex = Getter<int>(index), readCount = Getter<int>(count);
        // この最適化は、EffectedSourceInputConnection が対象にする同じバージョンのネイティブ所有者を読む。
        // 新規または再構築された処理器はここでは作らない。
        // ネイティブのレコードが入れ替わっても、エフェクトの参照と位置が同じなら再利用候補になる。
        private static readonly FieldInfo warmResources = WarmResources();
        private static readonly Type warmRow = warmResources.FieldType.GetGenericArguments()[0];
        private static readonly PropertyInfo warmProcessor = WarmProperty("Effect", typeof(IVideoEffectProcessor)),
            warmEffect = WarmProperty("EffectItem", typeof(IVideoEffect)), warmTime = WarmProperty("TimeSource", typeof(IItem)),
            warmIndex = WarmProperty("GroupIndex", typeof(int)), warmCount = WarmProperty("GroupCount", typeof(int));
        private static readonly Func<object, IVideoEffectProcessor> readWarmProcessor = Getter<IVideoEffectProcessor>(warmProcessor);
        private static readonly Func<object, IVideoEffect> readWarmEffect = Getter<IVideoEffect>(warmEffect);
        private static readonly Func<object, IItem> readWarmTime = Getter<IItem>(warmTime);
        private static readonly Func<object, int> readWarmIndex = Getter<int>(warmIndex), readWarmCount = Getter<int>(warmCount);
        // 対象バージョンに固定された内部レコードのメタデータだけを読むデリゲートを一度だけコンパイルする。
        // 公開ゲッターが返す正確な型を使い、リフレクションによるボックス化を避ける。
        private static Func<object, T> Getter<T>(PropertyInfo property)
        {
            if (property.PropertyType != typeof(T) || property.GetMethod is not { IsPublic: true, IsStatic: false }
                || property.GetIndexParameters().Length != 0)
            {
                throw new NotSupportedException("Native effect reader changed: " + property.Name);
            }

            var instance = Expression.Parameter(typeof(object), "instance");
            return Expression.Lambda<Func<object, T>>(Expression.Property(Expression.Convert(instance, property.DeclaringType!), property), instance).Compile();
        }
        private static FieldInfo WarmResources()
        {
            var owner = EffectedSourceInputConnection.ResolveTarget().DeclaringType!;
            var field = owner.GetField("resources", BindingFlags.NonPublic | BindingFlags.Instance);
            return field is { IsInitOnly: true } && field.FieldType.IsGenericType && field.FieldType.GetGenericTypeDefinition() == typeof(List<>)
                && field.FieldType.GetGenericArguments()[0].FullName == "YukkuriMovieMaker.Player.Video.TimeSourceAndEffectAndEffectResource"
                    ? field : throw new NotSupportedException("Native warm effect resource shape changed.");
        }
        private static PropertyInfo WarmProperty(string name, Type exact)
        {
            var property = warmRow.GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
            return property is { CanRead: true } && property.PropertyType == exact ? property : throw new NotSupportedException("Native warm effect property changed: " + name);
        }
        internal ManagedProcessorBinding? TryGetWarmManaged(object? owner, int position)
        {
            RequireCurrent();
            WarmProbeForTests?.Invoke("lookup owner=" + owner?.GetType().FullName + " position=" + position + " entries=" + Entries.Count);
            var processor = ReadWarmProcessor(owner, position, requireSameTiming: true);
            if (processor is null)
            {
                return null;
            }

            RequireCurrent();
            WarmProbeForTests?.Invoke("processor=" + processor.GetType().FullName);
            return (processor as OrdinaryEffectProcessorAdapter)?.ManagedBinding;
        }

        // 処理器の種別は YMM4 の再利用条件であるエフェクトのインスタンスと位置に従う。
        // 呼び出し側はメタデータを読む前後で順序を検証する。
        internal OrdinaryEffectProcessorAdapter? TryGetWarmProcessor(object? owner, int position)
        {
            CheckOpen();
            return ReadWarmProcessor(owner, position, requireSameTiming: false) as OrdinaryEffectProcessorAdapter;
        }

        private IVideoEffectProcessor? ReadWarmProcessor(object? owner, int position, bool requireSameTiming)
        {
            if ((uint)position >= (uint)Entries.Count)
            {
                return null;
            }

            if (validateAlternate is not null)
            {
                return ((List<(IVideoEffect Effect, IVideoEffectProcessor Processor)>)native)[position].Processor;
            }

            var expected = Entries[position];
            var row = FindReusableRow(owner, position, expected.Effect);
            if (row is null || requireSameTiming && (!ReferenceEquals(readWarmTime(row), expected.TimeSource)
                || readWarmIndex(row) != expected.GroupIndex || readWarmCount(row) != expected.GroupCount))
            {
                return null;
            }

            return readWarmProcessor(row);
        }

        internal static OrdinaryEffectProcessorAdapter? TryGetWarmProcessor(object? owner, int position, IVideoEffect effect)
            => FindReusableRow(owner, position, effect) is { } row
                ? readWarmProcessor(row) as OrdinaryEffectProcessorAdapter
                : null;

        private static object? FindReusableRow(object? owner, int position, IVideoEffect effect)
        {
            if (owner is null || !warmResources.DeclaringType!.IsInstanceOfType(owner)
                || warmResources.GetValue(owner) is not IList rows || (uint)position >= (uint)rows.Count)
            {
                return null;
            }

            var row = rows[position];
            return row is not null && row.GetType() == warmRow && ReferenceEquals(readWarmEffect(row), effect) ? row : null;
        }
        // 再利用する処理器へカラーマネジメント画素を渡す前に、保持されているネイティブ資源を確認する。
        // キャッシュの編集とエフェクトの実行順は、引き続き YMM4 が管理する。
        internal void RequireWarmAdmission(object owner, Action<IVideoEffectProcessor> require)
        {
            RequireCurrent();
            if (validateAlternate is not null)
            {
                foreach (var pair in (List<(IVideoEffect Effect, IVideoEffectProcessor Processor)>)native)
                {
                    require(pair.Processor);
                }
            }
            else
            {
                if (!warmResources.DeclaringType!.IsInstanceOfType(owner) || warmResources.GetValue(owner) is not IList rows)
                {
                    throw new NotSupportedException("Native effect cache unavailable for scoped admission.");
                }

                for (var position = 0; position < rows.Count && position < Entries.Count; position++)
                {
                    var row = rows[position];
                    if (row is null || row.GetType() != warmRow)
                    {
                        throw new NotSupportedException("Native effect cache row changed.");
                    }

                    var effect = readWarmEffect(row);
                    // 削除または差し替えられた行は、YMM4 の Update が破棄する。
                    // 再利用は同じ位置のエフェクトが同一インスタンスかどうかで判定する。
                    // ネイティブ側はその行を実行した後で TimeSource とグループの情報を更新する。
                    if (ReferenceEquals(Entries[position].Effect, effect))
                    {
                        require(readWarmProcessor(row));
                    }
                }
            }
            RequireCurrent();
        }
        private readonly IList native;
        private readonly object[] originals;
        private readonly Action check;
        private readonly int thread = Environment.CurrentManagedThreadId;
        private readonly Action? validateAlternate;
        private int closed;
        internal IReadOnlyList<Entry> Entries
        {
            get;
        }
        internal bool AppliesItemTransform
        {
            get;
        }
        internal bool StartsParentGroup(int position, IItem? item)
        {
            var entry = Entries[position];
            return entry.IsNonCompositeGroup && !ReferenceEquals(entry.TimeSource, item)
                && (position == 0 || !ReferenceEquals(entry.TimeSource, Entries[position - 1].TimeSource));
        }
        internal static Action<string>? WarmProbeForTests;
        private static PropertyInfo Property(string name, Type type)
        {
            var p = pairType.GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
            return p is { CanRead: true } && p.PropertyType == type ? p : throw new NotSupportedException("Native effect pair changed: " + name);
        }
        private static Entry Read(object pair)
        {
            if (pair.GetType() != pairType)
            {
                throw new ArgumentException("Exact native effect pair required.");
            }

            return new(readTime(pair) ?? throw new InvalidOperationException("Native effect TimeSource absent."),
                readEffect(pair) ?? throw new InvalidOperationException("Native effect item absent."), readIndex(pair), readCount(pair));
        }
        internal NativeEffectSequence(object list, Action requireCurrent, bool appliesItemTransform = true)
        {
            check = requireCurrent ?? throw new ArgumentNullException(nameof(requireCurrent));
            AppliesItemTransform = appliesItemTransform;
            if (list.GetType() != listType || list is not IList actual)
            {
                throw new ArgumentException("Exact native effect list required.");
            }

            native = actual;
            check();
            originals = native.Cast<object>().ToArray();
            Entries = Array.AsReadOnly(originals.Select(Read).ToArray());
            RequireOriginalListCurrent();
        }
        internal NativeEffectSequence(IItem timeSource, List<(IVideoEffect Effect, IVideoEffectProcessor Processor)> list,
            IReadOnlyList<IVideoEffect> selected, Action requireCurrent)
        {
            check = requireCurrent ?? throw new ArgumentNullException(nameof(requireCurrent));
            native = list;
            originals = [];
            var snapshot = list.ToArray();
            var expected = selected.ToArray();
            Entries = Array.AsReadOnly(snapshot.Select(pair => new Entry(timeSource, pair.Effect, 0, 1)).ToArray());
            validateAlternate = () =>
            {
                if (list.Count != snapshot.Length || expected.Length != snapshot.Length)
                {
                    throw new InvalidOperationException("Native Transition effect selection changed.");
                }

                for (var i = 0; i < snapshot.Length; i++)
                {
                    if (!ReferenceEquals(expected[i], snapshot[i].Effect))
                    {
                        throw new InvalidOperationException("Native Transition effect selection changed.");
                    }
                }

                for (var i = 0; i < snapshot.Length; i++)
                {
                    if (!ReferenceEquals(list[i].Effect, snapshot[i].Effect) || !ReferenceEquals(list[i].Processor, snapshot[i].Processor))
                    {
                        throw new InvalidOperationException("Native Transition processor order changed.");
                    }
                }
            };
            RequireCurrent();
        }
        internal void RequireCurrent()
        {
            CheckOpen();
            check();
            CheckOpen();
            if (validateAlternate is null)
            {
                return;
            }

            // 場面切り替えでは検査中にも別の処理器の確認が走るため、従来どおり前後で列を照合する。
            ValidateSnapshot();
            check();
            CheckOpen();
            ValidateSnapshot();
            CheckOpen();
        }

        internal void RequireOriginalListCurrent()
        {
            RequireCurrent();
            // 通常列は YMM4 が UpdateEffects で確定し、各段には列を渡さない。
            // 標準 Update への受け渡しで列を照合し、各段では現在の処理器との対応を確認する。
            if (validateAlternate is null)
            {
                ValidateSnapshot();
            }

            CheckOpen();
        }
        private void ValidateSnapshot()
        {
            if (validateAlternate is not null)
            {
                validateAlternate();
                return;
            }
            if (native.Count != originals.Length)
            {
                throw new InvalidOperationException("Native effect list changed during Update.");
            }

            for (var i = 0; i < originals.Length; i++)
            {
                if (!ReferenceEquals(native[i], originals[i]))
                {
                    throw new InvalidOperationException("Native effect order changed during Update.");
                }

                var pair = originals[i];
                var frozen = Entries[i];
                if (pair.GetType() != pairType)
                {
                    throw new ArgumentException("Exact native effect pair required.");
                }

                var actualTime = readTime(pair) ?? throw new InvalidOperationException("Native effect TimeSource absent.");
                var actualEffect = readEffect(pair) ?? throw new InvalidOperationException("Native effect item absent.");
                var actualIndex = readIndex(pair);
                var actualCount = readCount(pair);
                if (!ReferenceEquals(actualTime, frozen.TimeSource) || !ReferenceEquals(actualEffect, frozen.Effect) || actualIndex != frozen.GroupIndex || actualCount != frozen.GroupCount)
                {
                    throw new InvalidOperationException("Native effect membership or group changed during Update.");
                }
            }
        }
        internal EffectExecutionStamp BindOrdinary(int position, OrdinaryProcessorBinding binding, HostObjectIdentityMap identities,
            long input, long presentation, long context)
        {
            RequireCurrent();
            if ((uint)position >= (uint)Entries.Count || identities.Get(Entries[position].Effect) != binding.Effect)
            {
                throw new InvalidOperationException("Native factory effect differs from its ordered source Update.");
            }

            return binding.Execution(input, presentation, context);
        }
        internal void RequireBinding(int position, ManagedProcessorBinding binding, HostObjectIdentityMap identities)
        {
            RequireCurrent();
            if ((uint)position >= (uint)Entries.Count || identities.Get(Entries[position].Effect) != binding.Effect)
            {
                throw new InvalidOperationException("Managed native factory differs from its ordered source Update.");
            }

            _ = binding.Execution(1, 1, 1);
            RequireCurrent();
        }
        private void CheckOpen()
        {
            if (Volatile.Read(ref closed) != 0 || thread != Environment.CurrentManagedThreadId)
            {
                throw new InvalidOperationException("Native effect sequence escaped its original Update.");
            }
        }
        public void Dispose() => Interlocked.Exchange(ref closed, 1);
    }
}
