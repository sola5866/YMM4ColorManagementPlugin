using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.PluginApi;
using YukkuriMovieMaker.Player.Video;
using TypedEffectProcessor = YMM4ColorManagementPlugin.Rendering.DirectX.IColorManagedVideoEffectProcessor;

namespace YMM4ColorManagementPlugin.Integration.VideoEffects.Adapters
{
    // ネイティブの情報はホストが保持し、Pipeline は色、画像、DrawResult を一体で受理する。
    internal readonly record struct NativeEffectUpdateResult(DrawDescription Description, ID2D1Image Image);

    /// <summary>元の SDK 処理器を一つ保有し、同期的に呼び出します。
    /// 既存のフレームのトランザクションと描画グラフの寿命は、固定されたディスパッチャーが提供します。</summary>
    internal sealed class OrdinaryEffectProcessorAdapter : IVideoEffectProcessor
    {
        private static readonly object failureGate = new();
        private static readonly HashSet<OrdinaryEffectProcessorAdapter> failedOwners = [];
        private readonly object gate = new();
        private readonly IVideoEffectProcessor inner;
        private readonly IDisposable? ownedLifetime;
        internal ManagedProcessorBinding? ManagedBinding => ownedLifetime as ManagedProcessorBinding;
        private HostObjectId admittedRoot;
        private object? admittedOwner, admittedGraphics;
        internal bool Wraps(IVideoEffectProcessor processor) => ReferenceEquals(inner, processor);
        internal void Admit(HostObjectId root, object? nativeOwner, object graphics)
        {
            lock (gate)
            {
                if (admittedGraphics is not null || closing)
                {
                    throw new InvalidOperationException("Processor admission is already assigned or closed.");
                }

                admittedRoot = root;
                admittedOwner = nativeOwner;
                admittedGraphics = graphics;
            }
        }
        internal bool BelongsTo(HostObjectId root, object nativeOwner, object graphics)
        {
            lock (gate)
            {
                if (closing || admittedRoot != root || !ReferenceEquals(admittedGraphics, graphics))
                {
                    return false;
                }
                // 遷移処理はエフェクトループに入る前に処理器を作成する。
                // 最初の利用時に、観測した処理器を一つの所有者に結び付ける。
                admittedOwner ??= nativeOwner;
                return ReferenceEquals(admittedOwner, nativeOwner);
            }
        }
        private readonly Func<ID2D1Image, EffectDescription, Func<ID2D1Image, EffectDescription, NativeEffectUpdateResult>, NativeEffectUpdateResult> dispatch;
        private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private ID2D1Image? input, output;
        private ID2D1Image? nativeInput;
        private bool nativeInputKnown;
        private readonly List<ID2D1Image> uncertainNativeInputs = [];
        private long inputGeneration;
        private int calls;
        private bool updating, closing, cleanupStarted;
        private readonly bool hasStableManagedInput;
        private readonly Func<bool>? usesStandardInputNotifications;
        internal Task CpuClosure => completion.Task;
        internal OrdinaryEffectProcessorAdapter(IVideoEffectProcessor ownedInner,
            Func<ID2D1Image, EffectDescription, Func<ID2D1Image, EffectDescription, NativeEffectUpdateResult>, NativeEffectUpdateResult> dispatch,
            IDisposable? ownedLifetime = null, Func<bool>? usesStandardInputNotifications = null)
        {
            inner = ownedInner ?? throw new ArgumentNullException(nameof(ownedInner));
            this.dispatch = dispatch ?? throw new ArgumentNullException(nameof(dispatch));
            this.ownedLifetime = ownedLifetime;
            hasStableManagedInput = inner is IStableColorManagedEffectInput;
            this.usesStandardInputNotifications = usesStandardInputNotifications;
        }
        public ID2D1Image Output
        {
            get
            {
                lock (gate)
                {
                    ObjectDisposedException.ThrowIf(closing, this);
                    return output is { NativePointer: not 0 } image ? image : throw new InvalidOperationException("Ordinary processor has no committed output.");
                }
            }
        }
        public void SetInput(ID2D1Image? image)
        {
            // 前フレームの借用ラッパーを返却中でも、COM ポインターが同じなら YMM4 は SetInput を省略する。
            // 次回も同じ画像を安全に参照できるよう、独立した COM 参照を保持する。
            ID2D1Image? next = image?.QueryInterface<ID2D1Image>(), previous = null;
            try
            {
                lock (gate)
                {
                    ObjectDisposedException.ThrowIf(closing, this);
                    if (calls != 0)
                    {
                        throw new InvalidOperationException("Ordinary processor native call is already active.");
                    }

                    var generation = checked(inputGeneration + 1);
                    previous = input;
                    input = next;
                    next = null;
                    output = null;
                    inputGeneration = generation;
                }
            }
            finally { next?.Dispose(); previous?.Dispose(); }
        }
        public DrawDescription Update(EffectDescription description)
        {
            ID2D1Image original;
            long generation;
            nint pointer;
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closing, this);
                if (calls != 0)
                {
                    throw new InvalidOperationException("Ordinary processor native call is already active.");
                }

                original = input ?? throw new InvalidOperationException("Ordinary processor has no input.");
                pointer = original.NativePointer;
                if (pointer == 0)
                {
                    throw new ObjectDisposedException(nameof(original));
                }

                generation = inputGeneration;
                updating = true;
                calls++;
                output = null;
            }
            var thread = Environment.CurrentManagedThreadId;
            var open = true;
            var invoked = false;
            NativeEffectUpdateResult result = default;
            var errors = new List<Exception>();
            try
            {
                result = dispatch(original, description, InvokeOriginal);
                Check();
                if (!invoked || result.Image is not { NativePointer: not 0 } || result.Description is null)
                {
                    throw new InvalidOperationException("Ordinary dispatcher returned no complete native result.");
                }

                lock (gate)
                {
                    Check();
                    output = result.Image;
                }
            }
            catch (Exception failure)
            {
                errors.Add(failure);
                lock (gate)
                {
                    output = null;
                }
            }
            finally
            {
                open = false;
                lock (gate)
                {
                    updating = false;
                    calls--;
                }
                StartCleanupIfReady();
                if (completion.Task.IsFaulted)
                {
                    errors.AddRange(completion.Task.Exception!.Flatten().InnerExceptions);
                }
            }
            if (errors.Count == 1)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(errors[0]).Throw();
            }

            if (errors.Count != 0)
            {
                throw new AggregateException("Ordinary Update and processor cleanup failed.", errors);
            }

            return result.Description;

            NativeEffectUpdateResult InvokeOriginal(ID2D1Image converted, EffectDescription actual)
            {
                if (Environment.CurrentManagedThreadId != thread)
                {
                    throw new SynchronizationLockException("Ordinary native callback changed Update thread.");
                }

                Check();
                if (invoked)
                {
                    throw new InvalidOperationException("Ordinary native callback already consumed.");
                }

                invoked = true;
                if (converted is not { NativePointer: not 0 })
                {
                    throw new ObjectDisposedException(nameof(converted));
                }

                if (inner is TypedEffectProcessor && ManagedBinding is not null)
                {
                    var managedDraw = inner.Update(actual);
                    Check("after-typed-update");
                    return new(managedDraw, null!);
                }

                // 標準の通常処理器と同様に、COM 同一性が変わらなければ inner に渡したラッパーを保持する。
                // COM 参照を保持していても、フレームの処理権限は別に確認する。
                // 描画のディスパッチは毎フレーム実行する。
                // 再接続を通知として使う外部のカラーマネジメント処理器には、従来どおり毎回 SetInput を呼ぶ。
                if (!nativeInputKnown || nativeInput?.NativePointer != converted.NativePointer ||
                    ManagedBinding is not null && !hasStableManagedInput && usesStandardInputNotifications?.Invoke() != true)
                {
                    var next = converted.QueryInterface<ID2D1Image>();
                    var previous = nativeInput;
                    nativeInput = next;
                    nativeInputKnown = false;
                    try
                    {
                        inner.SetInput(next);
                        nativeInputKnown = true;
                    }
                    catch { if (previous is not null) { uncertainNativeInputs.Add(previous); } throw; }
                    try
                    {
                        previous?.Dispose();
                    }
                    catch { if (previous is not null) { uncertainNativeInputs.Add(previous); } throw; }
                }
                Check("after-set-input");
                var draw = inner.Update(actual);
                Check("after-update");
                var graph = inner.Output;
                Check("after-output");
                return new(draw, graph);
            }
            void Check(string phase = "dispatch")
            {
                if (!open || Environment.CurrentManagedThreadId != thread)
                {
                    throw new InvalidOperationException("Ordinary callback borrow ended.");
                }

                lock (gate)
                {
                    ObjectDisposedException.ThrowIf(closing, this);
                    if (!updating || inputGeneration != generation || !ReferenceEquals(input, original) || original.NativePointer != pointer)
                    {
                        throw new InvalidOperationException($"Ordinary processor input changed during Update: phase={phase}, processor={inner.GetType().FullName}, updating={updating}, generation={inputGeneration}/{generation}, sameInput={ReferenceEquals(input, original)}, pointer={original.NativePointer}/{pointer}.");
                    }
                }
            }
        }
        public void ClearInput()
        {
            ID2D1Image? previous;
            lock (gate)
            {
                // ホストの終了経路ですでに処理器の返却が済んでいても、ネイティブの所有者は
                // キャッシュの破棄前に ClearInput を呼ぶため、正常終了時は再度の返却を省く。
                if (closing && completion.Task.IsCompletedSuccessfully)
                {
                    return;
                }

                if (closing && completion.Task.IsFaulted)
                {
                    completion.Task.GetAwaiter().GetResult();
                }

                ObjectDisposedException.ThrowIf(closing, this);
                if (calls != 0)
                {
                    throw new InvalidOperationException("Ordinary processor native call is already active.");
                }

                previous = input;
                input = output = null;
                inputGeneration = checked(inputGeneration + 1);
                calls++;
            }
            var errors = new List<Exception>();
            try
            {
                nativeInputKnown = false;
                inner.ClearInput();
                ReleaseNativeInputs(errors);
                nativeInputKnown = true;
            }
            catch (Exception failure) { errors.Add(failure); }
            finally { try { previous?.Dispose(); } catch (Exception failure) { errors.Add(failure); } lock (gate) { calls--; } StartCleanupIfReady(); }
            if (completion.Task.IsFaulted)
            {
                errors.AddRange(completion.Task.Exception!.Flatten().InnerExceptions);
            }

            if (errors.Count == 1)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(errors[0]).Throw();
            }

            if (errors.Count != 0)
            {
                throw new AggregateException("Ordinary input clear and processor cleanup failed.", errors);
            }
        }
        internal Task Close()
        {
            lock (gate)
            {
                closing = true;
                output = null;
            }
            StartCleanupIfReady();
            return CpuClosure;
        }
        private void StartCleanupIfReady()
        {
            ID2D1Image? previous;
            lock (gate)
            {
                if (!closing || calls != 0 || cleanupStarted)
                {
                    return;
                }

                cleanupStarted = true;
                previous = input;
                input = null;
            }
            var errors = new List<Exception>();
            var nativeReleased = false;
            try
            {
                // YMM4 は処理器を破棄する前に入力を解除する。通常処理器への解除が成功済みなら、
                // 再接続や失敗で状態が変わったときだけ後片付けから解除する。
                if (ManagedBinding is not null || inner is IColorManagedVideoEffectProcessor ||
                    !nativeInputKnown || nativeInput is not null)
                {
                    nativeInputKnown = false;
                    inner.ClearInput();
                }

                nativeReleased = true;
            }
            catch (Exception failure) { errors.Add(failure); }
            try
            {
                inner.Dispose();
                nativeReleased = true;
            }
            catch (Exception failure) { errors.Add(failure); }
            if (nativeReleased)
            {
                ReleaseNativeInputs(errors);
            }

            try
            {
                previous?.Dispose();
            }
            catch (Exception failure) { errors.Add(failure); }
            try
            {
                ownedLifetime?.Dispose();
            }
            catch (Exception failure) { errors.Add(failure); }
            Task terminal = Task.CompletedTask;
            try
            {
                terminal = ownedLifetime is ManagedProcessorBinding managedBinding ? managedBinding.Participant.TerminalCompletion
                    : inner is IColorManagedVideoEffectProcessor current ? current.Completion
                    : Task.CompletedTask;
                if (terminal is null)
                {
                    throw new InvalidOperationException("Managed effect returned no terminal completion.");
                }
            }
            catch (Exception failure) { errors.Add(failure); terminal = Task.CompletedTask; }
            if (ownedLifetime is ManagedProcessorBinding managed)
            {
                terminal = WhenRetired([terminal, managed.Frames.Completion]);
            }
            // 判明した後片付けの失敗は、別の完了証明を待たずに通知する。
            if (errors.Count != 0)
            {
                FailCleanup(errors);
            }

            _ = CompleteCleanupAsync(terminal);
        }
        private void FailCleanup(IEnumerable<Exception> errors)
        {
            lock (failureGate)
            {
                failedOwners.Add(this);
            }

            completion.TrySetException(new AggregateException("Ordinary processor CPU cleanup failed.", errors));
        }
        private void ReleaseNativeInputs(List<Exception> errors)
        {
            nativeInputKnown = false;
            var old = nativeInput;
            nativeInput = null;
            var pending = uncertainNativeInputs.ToArray();
            uncertainNativeInputs.Clear();
            foreach (var image in pending.Prepend(old).Where(image => image is not null))
            {
                try
                {
                    image!.Dispose();
                }
                catch (Exception failure) { uncertainNativeInputs.Add(image!); errors.Add(failure); }
            }
        }
        private async Task CompleteCleanupAsync(Task terminal)
        {
            try
            {
                await terminal.ConfigureAwait(false);
                completion.TrySetResult();
            }
            catch (Exception failure) { FailCleanup([failure]); }
        }
        public void Dispose()
        {
            var closed = Close();
            if (closed.IsCompleted)
            {
                closed.GetAwaiter().GetResult();
            }
        }
        // 終了時の失敗は、関係しない借用出力の返却を待たずに観測できる。
        // 完了を確認できなかった資源は、Rendering の各セッションが独立して保持する。
        private static async Task WhenRetired(IReadOnlyList<Task> proofs)
        {
            var pending = proofs.Where(proof => !proof.IsCompleted).ToList();
            while (true)
            {
                var failures = new List<Exception>();
                foreach (var proof in proofs)
                {
                    if (proof.IsFaulted)
                    {
                        failures.AddRange(proof.Exception!.Flatten().InnerExceptions);
                    }
                    else if (proof.IsCanceled)
                    {
                        try
                        {
                            proof.GetAwaiter().GetResult();
                        }
                        catch (Exception error) { failures.Add(error); }
                    }
                }

                if (failures.Count != 0)
                {
                    throw new AggregateException("Effect processor retirement failed.", failures);
                }

                pending.RemoveAll(proof => proof.IsCompleted);
                if (pending.Count == 0)
                {
                    await Task.WhenAll(proofs).ConfigureAwait(false);
                    return;
                }
                await Task.WhenAny(pending).ConfigureAwait(false);
            }
        }
    }
}
