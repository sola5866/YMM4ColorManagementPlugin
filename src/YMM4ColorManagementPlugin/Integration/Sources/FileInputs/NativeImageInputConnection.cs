using YMM4ColorManagementPlugin.Integration.Composition.Timeline.RootUpdates;
using YMM4ColorManagementPlugin.Integration.Sources.TimelineInputs;
using YMM4ColorManagementPlugin.PluginApi.Bindings;
using YMM4ColorManagementPlugin.PluginApi.Bindings.ImageAcquisition;
using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.FileSource;
using YMM4ColorManagementPlugin.PluginApi.Registration;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Acquisition;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership;
using YMM4ColorManagementPlugin.Rendering.DirectX.Transforms;
using YMM4ColorManagementPlugin.ColorPipeline.Projects;
using System.IO;
using System.Numerics;
using System.Runtime.CompilerServices;
using Vortice.Direct2D1;
using YukkuriMovieMaker.Project.Items;
using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.ColorPipeline.Composition;
using YMM4ColorManagementPlugin.ColorPipeline.Effects;
using YMM4ColorManagementPlugin.ColorPipeline.Input.Sessions.Image;
using YMM4ColorManagementPlugin.Integration.Composition;
using YMM4ColorManagementPlugin.Integration.Ymm4Connections.PublicApi;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.Integration.Sources.FileInputs
{
    /// <summary>実際のネイティブ画像との対応を確かめ、要求を同期的に処理します。
    /// 受理したルートごとに配置を決める権限を保有します。取得済みのビットマップは不変の相対白の入力面を所有し、
    /// 要求とフレームの処理権限は毎回発行します。</summary>
    internal sealed class NativeImageInputConnection
    {
        private sealed class NativeState
        {
            internal long Generation; internal int Busy; internal volatile bool Closed;
            internal HostObjectId Root, Source;
            internal WeakReference<Entry>? PreparedEntry;
        }
        private sealed record PreparedPlacement(string Path, double White, OriginalImageAcquisition Acquisition,
            EffectColorDescription Actual, ManagedInputInterpretation Interpretation);
        private sealed record OriginalFacts(long Host, long Participant, long Backend, string Provider, int Capability, Guid AcquisitionId, int Width, int Height,
            ImageDeviceColorModel Model, int Depth, int Index, bool Gray, AlphaMode Alpha, OriginalImageColorKind Kind, int Resolution);
        // 同じネイティブ入力の利用範囲につき、完成した画像を一つ保持する。
        // ワーカーが配置を行う権限は現在のコールバックから発行し、この項目には保持しない。
        private sealed class Entry(ID2D1Bitmap bitmap, YukkuriMovieMaker.Commons.IGraphicsDevicesAndContext devices,
            DirectXFrameIdentityOwner identity, OriginalFacts facts, DirectXImageFrameFactory factory)
        {
            internal readonly ID2D1Bitmap Bitmap = bitmap;
            internal readonly YukkuriMovieMaker.Commons.IGraphicsDevicesAndContext Devices = devices;
            internal readonly DirectXFrameIdentityOwner Identity = identity;
            internal readonly ExecutionContextStamp Context = identity.Stamp;
            internal readonly OriginalFacts Facts = facts;
            internal readonly DirectXImageFrameFactory Factory = factory;
            internal DirectXCompletedOriginalImage? Completed;
            internal PreparedPlacement? Prepared;
            internal int Users;
            internal volatile bool Closed; internal bool Returned;
        }
        private readonly object cacheGate = new();
        private readonly List<Entry> entries = [];
        private readonly List<DirectXImageFrameFactory> failedFactories = [];
        private readonly DirectXImageMemoryBudget imageMemory = new();
        private readonly Action<Task> track;
        internal DirectXImageMemoryBudget.Snapshot MemoryForTests => imageMemory.Capture();
        internal bool DisableGpuReuseForTests;
        internal Action<DirectXImageFrameFactory>? FactoryUsedForTests;
        internal long PreparedPlacementHitsForTests;
        internal long PreparedSurfaceHitsForTests;
        internal int ActiveImageCountForTests
        {
            get
            {
                lock (cacheGate)
                {
                    return entries.Count;
                }
            }
        }

        private readonly HostComposition host;
        private readonly StockBitmapProvenance? provenance;
        private readonly ConditionalWeakTable<object, NativeState> native = new();
        private readonly ImageInputAdmission admission;
        private readonly SelectedOriginalImageSource originalSource;
        private IRegistration? originalRegistration;
        private volatile bool closing;
        internal Action? BeforeReadForTests;
        internal Action<DirectXCompletedOriginalImage>? BeforeOriginalAdoptionForTests;
        internal Action<DirectXCompletedOriginalImage, DirectXTransformOutputLease>? AfterOriginalAdoptionForTests;
        internal NativeImageInputConnection(HostComposition host, StockBitmapProvenance? provenance = null, Action<Task>? track = null)
        {
            this.host = host;
            this.provenance = provenance;
            this.track = track ?? (_ => { });
            admission = PipelineComposition.CreateImageInputAdmission(() => !closing);
            originalSource = new();
            admission.Open();
        }
        internal void Install()
        {
            lock (cacheGate)
            {
                ObjectDisposedException.ThrowIf(closing, this);
                if (host.Api?.Descriptor.Roles.Contains(PluginRole.ImageSource) != true)
                {
                    return;
                }

                if (originalRegistration is not null)
                {
                    throw new InvalidOperationException("Original image source is already registered.");
                }

                originalRegistration = host.Registry.Register(originalSource, originalSource.Descriptor.Identity);
            }
        }
        internal BindingStamp CaptureOriginalBinding()
        {
            var snapshot = host.Registry.CaptureSnapshot();
            if (!host.Registry.TryAcquireBinding(snapshot, originalSource.Descriptor.Identity, ExecutionDomain.Input, out var binding) || binding is null)
            {
                throw new InvalidOperationException("original-image-provider-admission-closed");
            }

            using (binding)
            {
                return binding.Stamp;
            }
        }

        internal OriginalImageAcquisition AdoptOriginal(IOriginalImageLease image, BindingStamp admitted)
            => new(image, originalSource.Descriptor.Identity, admitted);
        internal OriginalImageAcquisition CaptureOriginal(string path)
        {
            var snapshot = host.Registry.CaptureSnapshot();
            if (!ImageSourceBinding.TryAcquireOriginalCpu(host.Registry, snapshot, new(path, CancellationToken.None)
            {
                CpuMemory = host.CpuMemory
            }, out var scope, out var reason, originalSource.Descriptor.Identity) || scope is null)
            {
                if (reason.StartsWith(ImageSourceBinding.StandardWicRequiredPrefix, StringComparison.Ordinal))
                {
                    throw new OriginalImageRequiresStandardWicException(reason[ImageSourceBinding.StandardWicRequiredPrefix.Length..]);
                }

                throw new InvalidOperationException("native-original-image-acquisition-failed:" + reason);
            }

            using (scope)
            {
                ValidateOriginal(scope, host.CpuMemory);
                return scope.DetachAcquisition();
            }
        }
        internal void CloseNative(object owner)
        {
            lock (cacheGate)
            {
                if (native.TryGetValue(owner, out var state))
                {
                    state.Closed = true;
                }
            }
        }
        internal void CloseRoot(object owner)
        {
            var id = host.Identities.Get(owner);
            lock (cacheGate)
            {
                foreach (var pair in native)
                {
                    if (pair.Value.Root == id || pair.Value.Source == id)
                    {
                        pair.Value.Closed = true;
                    }
                }
            }
        }
        internal void RetireBitmap(ID2D1Bitmap bitmap)
            => RetireEntries(entry => ReferenceEquals(entry.Bitmap, bitmap));
        internal void RetireContext(ExecutionContextStamp context)
            => RetireEntries(entry => entry.Context == context);
        private void RetireEntries(Func<Entry, bool> matches)
        {
            Entry[] returned;
            lock (cacheGate)
            {
                returned = entries.Where(matches).ToArray();
                foreach (var entry in returned)
                {
                    entry.Closed = true;
                    entries.Remove(entry);
                }
            }
            var errors = new List<Exception>();
            foreach (var entry in returned)
            {
                ReturnEntry(entry, errors);
            }

            if (errors.Count != 0)
            {
                throw new AggregateException("native-image-bitmap-retirement-failed", errors);
            }
        }
        private void ReturnEntry(Entry entry, List<Exception> errors)
        {
            lock (cacheGate)
            {
                if (!entry.Closed || entry.Users != 0 || entry.Returned)
                {
                    return;
                }

                entry.Returned = true;
            }
            Return(entry.Completed, errors);
            entry.Completed = null;
            try
            {
                entry.Factory.Dispose();
            }
            catch (Exception error) { lock (cacheGate) { failedFactories.Add(entry.Factory); } errors.Add(error); }
        }
        private Entry AcquireEntry(NativeState state, NativeStockLeafObservation leaf,
            NativeTimelineRootScopeConnection.Scope root, OriginalImageReadScope original)
        {
            var bitmap = leaf.ImageProvider.Output;
            var identity = root.ObserveInputIdentity(leaf.Devices);
            identity.RequireHealthyDevice(leaf.Devices.DeviceContext);
            var d = original.Description;
            var binding = original.Binding;
            var facts = new OriginalFacts(binding.HostGeneration, binding.ParticipantGeneration, binding.BackendGeneration, binding.ProviderId, binding.CapabilityRevision, d.AcquisitionId, d.Width, d.Height, d.Model, d.SampleDepth,
                d.OriginalIndexDepth, d.OriginalGray, d.SampleAlpha, d.SourceColor.Kind, OriginalImageSourceColor.ResolutionVersion);
            Entry[] stale;
            lock (cacheGate)
            {
                stale = entries.Where(e => !e.Identity.IsCurrent(e.Devices.DeviceContext)).ToArray();
                foreach (var entry in stale)
                {
                    entry.Closed = true;
                    entries.Remove(entry);
                }
            }
            var failures = new List<Exception>();
            foreach (var entry in stale)
            {
                ReturnEntry(entry, failures);
            }

            if (failures.Count != 0)
            {
                throw new AggregateException("native-image-domain-retirement-failed", failures);
            }

            lock (cacheGate)
            {
                if (closing || state.Closed || provenance?.HasOriginal(bitmap) != true)
                {
                    throw new InvalidOperationException("native-image-admission-closed");
                }

                var entry = DisableGpuReuseForTests ? null : entries.FirstOrDefault(e => !e.Closed && ReferenceEquals(e.Bitmap, bitmap)
                    && ReferenceEquals(e.Devices, leaf.Devices) && ReferenceEquals(e.Identity, identity)
                    && e.Context == identity.Stamp);
                if (entry is not null && entry.Facts != facts)
                {
                    throw new InvalidOperationException("native-image-acquisition-facts-changed");
                }

                if (entry is null)
                {
                    var factory = new DirectXImageFrameFactory(leaf.Devices.DeviceContext, imageMemory, identity.MemoryBudget);
                    entry = new(bitmap, leaf.Devices, identity, facts, factory);
                    entries.Add(entry);
                    track(factory.Completion);
                }
                entry.Users = checked(entry.Users + 1);
                return entry;
            }
        }
        private Entry? TryAcquirePreparedEntry(NativeState state, ID2D1Bitmap bitmap,
            NativeStockLeafObservation leaf, NativeTimelineRootScopeConnection.Scope root)
        {
            if (DisableGpuReuseForTests || state.PreparedEntry is null || !state.PreparedEntry.TryGetTarget(out var entry)
                || !ReferenceEquals(entry.Bitmap, bitmap) || !ReferenceEquals(entry.Devices, leaf.Devices)
                || !ReferenceEquals(entry.Identity, root.ObserveInputIdentity(leaf.Devices)) || !entry.Identity.IsCurrent(leaf.Devices.DeviceContext))
            {
                return null;
            }

            lock (cacheGate)
            {
                if (closing || state.Closed || entry.Closed)
                {
                    return null;
                }

                entry.Users = checked(entry.Users + 1);
                return entry;
            }
        }
        private static DirectXCompletedOriginalImage RetainCompleted(Entry entry, Action requireCurrent)
        {
            var completed = entry.Completed!;
            if (completed.Context == entry.Factory.Context)
            {
                return entry.Factory.RetainOriginalImage(completed, requireCurrent);
            }

            requireCurrent();
            entry.Identity.RequireHealthyDevice(entry.Devices.DeviceContext);
            return completed.Retain();
        }

        private void FinishEntry(Entry entry, bool failed, List<Exception> errors)
        {
            lock (cacheGate)
            {
                if (failed || closing || DisableGpuReuseForTests)
                {
                    entry.Closed = true;
                    entries.Remove(entry);
                }
                if (--entry.Users < 0)
                {
                    throw new InvalidOperationException("native-image-entry-double-return");
                }
            }
            ReturnEntry(entry, errors);
        }
        internal Task Close(Task? originalFactories = null)
        {
            closing = true;
            return Task.Run(async () =>
            {
                admission.CloseAndDrain(TimeSpan.FromSeconds(10));
                if (originalFactories is not null)
                {
                    await originalFactories.ConfigureAwait(false);
                }

                Entry[] returned;
                lock (cacheGate)
                {
                    returned = entries.ToArray();
                    entries.Clear();
                    foreach (var entry in returned)
                    {
                        entry.Closed = true;
                    }
                }
                var errors = new List<Exception>();
                foreach (var entry in returned)
                {
                    ReturnEntry(entry, errors);
                }

                Return(originalRegistration, errors);
                originalRegistration = null;
                if (errors.Count != 0)
                {
                    throw new AggregateException("native-image-close-failed", errors);
                }
            });
        }
        internal DirectXTransformOutputLease? Import(NativeStockLeafObservation? leaf, NativeTimelineRootScopeConnection.Scope root,
            out ManagedInputInterpretation interpretation, out EffectColorDescription? actual, out object? immutableStorageIdentity,
            bool allowPreparedPlacement = false)
        {
            interpretation = ManagedInputInterpretation.Unavailable;
            actual = null;
            immutableStorageIdentity = null;
            if (leaf is null || leaf.IsTachie || leaf.Item is not ImageItem item)
            {
                return null;
            }

            leaf.RequireCurrent();
            // 素材が存在しない場合や読み込みに失敗した場合は、YMM4 が返す代替画像を維持する。
            if (leaf.IsEmptyImage)
            {
                return null;
            }

            var kind = provenance?.GetInputKind(leaf.ImageProvider, leaf.Devices) ?? StockBitmapProvenance.InputKind.Unobserved;
            if (kind == StockBitmapProvenance.InputKind.StandardCompleted)
            {
                return null;
            }

            if (kind != StockBitmapProvenance.InputKind.OriginalRequired)
            {
                throw new InvalidOperationException("original-image-stock-acquisition-unavailable");
            }

            var state = native.GetValue(leaf.NativeOwner, _ => new());
            if (Interlocked.CompareExchange(ref state.Busy, 1, 0) != 0)
            {
                throw new InvalidOperationException("native-image-read-reentered");
            }

            var errors = new List<Exception>();
            DirectXTransformOutputLease? result = null;
            ImageInputAdmission.Lease? admitted = null;
            DirectXImageFrameFactory? factory = null;
            Entry? entry = null;
            EffectColorDescription? acceptedActual = null;
            object? acceptedStorageIdentity = null;
            var acceptedInterpretation = ManagedInputInterpretation.Unavailable;
            try
            {
                Execute();
            }
            catch (Exception error) { errors.Add(error); }
            finally
            {
                Volatile.Write(ref state.Busy, 0);
                if (entry is not null)
                {
                    FinishEntry(entry, errors.Count != 0, errors);
                }

                Return(admitted, errors);
            }
            if (errors.Count == 0)
            {
                try
                {
                    interpretation = acceptedInterpretation;
                    actual = acceptedActual;
                    immutableStorageIdentity = acceptedStorageIdentity;
                    return result;
                }
                catch (Exception error) { errors.Add(error); }
            }
            Return(result, errors);
            if (errors.Count == 1)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(errors[0]).Throw();
            }

            throw new AggregateException("native-image-import-failed", errors);
            void Execute()
            {
                BeforeReadForTests?.Invoke();
                var path = leaf.NativeImagePath;
                admitted = admission.TryEnter();
                if (admitted is null)
                {
                    throw new InvalidOperationException("native-image-admission-closed");
                }

                var snapshot = host.Registry.CaptureSnapshot();
                if (!snapshot.Participants.Any(p => p.Descriptor.Identity.Role == PluginRole.ImageSource))
                {
                    throw new InvalidOperationException("native-image-participant-lost");
                }

                if (string.IsNullOrWhiteSpace(path))
                {
                    throw new InvalidOperationException("native-image-path-lost");
                }

                var generation = Interlocked.Increment(ref state.Generation);
                var thread = Environment.CurrentManagedThreadId;
                state.Root = root.Token.Frame.Root;
                state.Source = root.Token.Frame.Source;
                var definitionOwner = root.DefinitionOwner;
                var definitionSnapshot = definitionOwner.Snapshot;
                DefinitionsCurrent();
                var placement = root.ColorOperation.InputPlacement;

                var stock = provenance ?? throw new InvalidOperationException("native-image-stock-provenance-required");
                ID2D1Bitmap? preparedBitmap = null;
                OriginalImageAcquisition? preparedAcquisition = null;
                // 素材に実際に付いている ICC の解釈は、画像の取り込み処理が担当する。
                // 保存済みの項目別の上書き指定は、旧プロジェクトの保存と再読み込みで維持する。
                void DefinitionsCurrent()
                {
                    if (!ReferenceEquals(root.DefinitionOwner, definitionOwner) || !ReferenceEquals(definitionOwner.Snapshot, definitionSnapshot))
                    {
                        throw new InvalidOperationException("native-image-input-definition-changed");
                    }
                }
                void RequestCurrent()
                {
                    if (closing || state.Closed || state.Generation != generation || thread != Environment.CurrentManagedThreadId ||
                        !admission.IsActive || !admitted.IsCurrent)
                    {
                        throw new InvalidOperationException("native-image-correspondence-changed");
                    }

                    DefinitionsCurrent();
                }
                void Current()
                {
                    leaf.RequireCurrent();
                    root.RequireCurrent();
                    RequestCurrent();
                }
                Current();
                if (allowPreparedPlacement && !DisableGpuReuseForTests)
                {
                    preparedBitmap = leaf.ImageProvider.Output;
                    preparedAcquisition = stock.RequireOriginal(preparedBitmap);
                }
                if (preparedBitmap is not null && preparedAcquisition is not null
                    && TryAcquirePreparedEntry(state, preparedBitmap, leaf, root) is { } preparedEntry)
                {
                    entry = preparedEntry;
                    PreparedPlacement? prepared;
                    lock (entry)
                    {
                        prepared = entry.Prepared;
                    }

                    if (prepared is not null && prepared.Path == path && prepared.White == placement.SdrWhiteNits
                        && ReferenceEquals(prepared.Acquisition, preparedAcquisition))
                    {
                        using var binding = preparedAcquisition.BindCompleted(host.Registry, snapshot);
                        void RequireExactOriginal()
                        {
                            Current();
                            if (!ReferenceEquals(leaf.ImageProvider.Output, preparedBitmap)
                                || !stock.IsCurrentOriginal(preparedBitmap, preparedAcquisition))
                            {
                                throw new InvalidOperationException("native-image-acquisition-retired");
                            }
                        }
                        void RequireBinding()
                        {
                            RequestCurrent();
                            if (entry.Closed || !binding.IsCurrent)
                            {
                                throw new InvalidOperationException("native-image-acquisition-retired");
                            }
                        }
                        factory = entry.Factory;
                        FactoryUsedForTests?.Invoke(factory);
                        using var completed = RetainCompleted(entry, RequireBinding);
                        BeforeOriginalAdoptionForTests?.Invoke(completed);
                        RequireExactOriginal();
                        RequireBinding();
                        var authority = host.Frames.AcquireUpdateReadAuthority(root.Source, root.Token);
                        result = completed.ImportOriginal(binding.Stamp, root.Identity, root.Context, authority,
                            PipelineComposition.CreateFrameUseFactory(), prepared.Actual, RequireBinding);
                        AfterOriginalAdoptionForTests?.Invoke(completed, result);
                        if (!admission.TryCommit(admitted, () =>
                        {
                            RequireExactOriginal();
                            RequireBinding();
                            return host.Registry.RunCurrentTransfer(binding, CancellationToken.None, static () => true);
                        }))
                        {
                            throw new InvalidOperationException("native-original-image-commit-rejected");
                        }

                        acceptedActual = prepared.Actual;
                        acceptedStorageIdentity = completed.StorageIdentity;
                        acceptedInterpretation = prepared.Interpretation;
                        Interlocked.Increment(ref PreparedPlacementHitsForTests);
                        return;
                    }
                    FinishEntry(preparedEntry, failed: false, errors);
                    entry = null;
                    if (errors.Count != 0)
                    {
                        throw new AggregateException("native-image-prepared-entry-return-failed", errors.ToArray());
                    }
                }
                var request = new ImageSourceAttachRequest(host.Identities.Get(leaf.NativeOwner), path,
                    generation, root.Token.Context, CancellationToken.None)
                {
                    CpuMemory = root.Identity.MemoryBudget?.Cpu
                };
                {
                    using var original = stock.BorrowOriginal(leaf.ImageProvider, leaf.Devices, host.Registry, snapshot, request);
                    Current();
                    original.RequireCurrent();
                    entry = AcquireEntry(state, leaf, root, original);
                    factory = entry.Factory;
                    FactoryUsedForTests?.Invoke(factory);
                    void EntryCurrent()
                    {
                        Current();
                        if (entry.Closed || !entry.Identity.IsCurrent(leaf.Devices.DeviceContext) || !stock.HasOriginal(entry.Bitmap))
                        {
                            throw new InvalidOperationException("native-image-acquisition-retired");
                        }
                    }
                    EntryCurrent();
                    DirectXCompletedOriginalImage completed;
                    lock (entry)
                    {
                        if (entry.Completed is null)
                        {
                            using var prepared = DisableGpuReuseForTests ? null : stock.TakePreparedOriginal(entry.Bitmap);
                            if (prepared?.MatchesPreparedInput(entry.Identity, leaf.Devices.DeviceContext, original.Description) == true)
                            {
                                entry.Completed = prepared.Retain();
                                Interlocked.Increment(ref PreparedSurfaceHitsForTests);
                            }
                            else
                            {
                                entry.Completed = factory.AcquireOriginalImage(original, request, EntryCurrent);
                            }

                            completed = entry.Completed.Retain();
                        }
                        else
                        {
                            completed = RetainCompleted(entry, EntryCurrent);
                        }
                    }
                    using var completedUse = completed;
                    var nativeSize = leaf.ImageSize;
                    if (nativeSize.Width != completed.Width || nativeSize.Height != completed.Height)
                    {
                        throw new NotSupportedException("native-image-decode-geometry-differs");
                    }

                    acceptedActual = completed.DescribePlacement(placement.SdrWhiteNits);
                    acceptedStorageIdentity = completed.StorageIdentity;
                    void OriginalCurrent()
                    {
                        EntryCurrent();
                        original.RequireCurrent();
                    }
                    BeforeOriginalAdoptionForTests?.Invoke(completed);
                    OriginalCurrent();
                    var authority = host.Frames.AcquireUpdateReadAuthority(root.Source, root.Token);
                    result = completed.ImportOriginal(original.Binding, root.Identity, root.Context, authority,
                        PipelineComposition.CreateFrameUseFactory(), acceptedActual, OriginalCurrent);
                    AfterOriginalAdoptionForTests?.Invoke(completed, result);
                    OriginalCurrent();
                    if (!admission.TryCommit(admitted, () => { OriginalCurrent(); return original.TryCommit(); }))
                    {
                        throw new InvalidOperationException("native-original-image-commit-rejected");
                    }
                    // 処理に使う色記述子は解決済みなので、その結果から素材の解釈を作る。
                    // 旧経路の ICC 定義や変換記録の生成・保存は行わない。
                    acceptedInterpretation = ManagedInputInterpretation.FromSource(new(completed.AcquisitionId.ToString("N"),
                        "image", acceptedActual.Encoding, acceptedActual.Semantics, placement.SdrWhiteNits));
                    if (result.Info.IccColor is not null)
                    {
                        acceptedInterpretation = acceptedInterpretation.WithReferencePeak(
                            acceptedActual.Semantics.ReferenceWhiteNits, ManagedInputBasisOrigin.Source);
                    }

                    if (preparedAcquisition is not null && ReferenceEquals(preparedBitmap, entry.Bitmap)
                        && stock.IsCurrentOriginal(entry.Bitmap, preparedAcquisition))
                    {
                        lock (entry)
                        {
                            entry.Prepared = new(path, placement.SdrWhiteNits, preparedAcquisition, acceptedActual, acceptedInterpretation);
                        }

                        state.PreparedEntry = new(entry);
                    }
                    return;
                }

            }

        }
        internal static OriginalImageReadScope AcquireOriginal(ParticipantRegistry registry, ParticipantSnapshot snapshot, ImageSourceAttachRequest request)
        {
            if (!ImageSourceBinding.TryAcquireOriginal(registry, snapshot, request, out var scope, out var reason) || scope is null)
            {
                request.Cancellation.ThrowIfCancellationRequested();
                throw new InvalidOperationException("native-original-image-acquisition-failed:" + reason);
            }
            try
            {
                ValidateOriginal(scope, request.CpuMemory);
                return scope;
            }
            catch { scope.Dispose(); throw; }
        }
        private static void ValidateOriginal(OriginalImageReadScope scope, ICpuResourceMemoryBudget? budget)
        {
            scope.RequireCurrent();
            var description = scope.Description;
            var color = description.SourceColor;
            if (color.Kind == OriginalImageColorKind.EmbeddedIcc)
            {
                YMM4ColorManagementPlugin.ColorModel.Icc.OriginalImageColorAdmission.RequireIcc(
                    description, providerValidatedIcc: scope.Storage is ITrustedOriginalImageLease, budget);
            }
            else
            {
                var expected = new ColorEncoding(YMM4ColorManagementPlugin.ColorModel.Presets.SharedColorPresetCatalog.GetBuiltIn()
                    .GetDocument("bt709-d65-srgb").Reference(DefinitionScope.Catalog), new());
                if (!expected.Equals(color.SrgbEncoding))
                {
                    throw new NotSupportedException("original-image-srgb-description-invalid");
                }
            }
            scope.RequireCurrent();
        }
        private static void Return(IDisposable? value, List<Exception> errors)
        {
            try
            {
                value?.Dispose();
            }
            catch (Exception error) { errors.Add(error); }
        }
    }
}
