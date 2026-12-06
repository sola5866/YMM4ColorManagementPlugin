using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.FileSource;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.ColorModel.Catalog;
using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.ColorModel.Icc;
using YMM4ColorManagementPlugin.ColorModel.Presets;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Icc;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Completion;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Acquisition
{
    internal sealed partial class DirectXImageFrameFactory
    {
        private OriginalImageRenderFailure? originalStopReason;
        internal bool OriginalCompletionUnknownForTests;
        internal Action? BeforeOriginalSurfaceForTests;
        internal Action? BeforeOriginalPreparationReturnForTests;
        internal TimeSpan OriginalCompletionTimeoutForTests = TimeSpan.FromSeconds(10);
        internal static SourceRgbDescription DescribeOriginal(OriginalImageDescription original)
        {
            var catalog = SharedColorPresetCatalog.GetBuiltIn();
            var id = original.SourceColor.Kind == OriginalImageColorKind.EmbeddedIcc ? "bt2020-d65-linear" : "bt709-d65-srgb";
            var encoding = new ColorEncoding(catalog.GetDocument(id).Reference(DefinitionScope.Catalog), new());
            var facts = RgbFrameDescriptionResolver.Create(new ColorDefinitionView(catalog), encoding, EffectReferenceKind.DisplayReferred, RgbLuminanceState.RelativeWhite, 1, 1);
            var result = new SourceRgbDescription(encoding, facts.Pixels, facts.Semantics);
            SourceRgbDescriptionResolver.ValidateImageFacts(result, original);
            return result;
        }
        internal DirectXCompletedOriginalImage CreateOriginalImage(IOriginalImageLease original, CancellationToken cancellation = default, Action? requireCurrent = null)
            => CreateImages(original, cancellation, requireCurrent, OriginalImageRenderTarget.OriginalRgb).Output;
        internal DirectXCompletedOriginalImage CreateStandardImage(IOriginalImageLease original, CancellationToken cancellation = default, Action? requireCurrent = null)
            => CreateImages(original, cancellation, requireCurrent, OriginalImageRenderTarget.StandardBgra).Output;
        internal DirectXCompletedOriginalImage CreateSrgbBrushImage(IOriginalImageLease original, CancellationToken cancellation, Action requireCurrent)
            => CreateImages(original, cancellation, requireCurrent, OriginalImageRenderTarget.BrushSrgb).Output;
        internal static bool CanShareStandardRgbInput(OriginalImageDescription image)
            => image.SourceColor.Kind == OriginalImageColorKind.AssumedSrgb
                && image.Model == ImageDeviceColorModel.Rgb
                && image.SampleAlpha is AlphaMode.Straight or AlphaMode.Opaque;

        internal (DirectXCompletedOriginalImage Standard, DirectXCompletedOriginalImage? Original) CreateStandardImageWithOriginal(
            IOriginalImageLease original, CancellationToken cancellation = default, Action? requireCurrent = null)
            => CreateImages(original, cancellation, requireCurrent, OriginalImageRenderTarget.StandardBgra, retainStandardRgbInput: true);

        private (DirectXCompletedOriginalImage Output, DirectXCompletedOriginalImage? Original) CreateImages(
            IOriginalImageLease original, CancellationToken cancellation, Action? requireCurrent,
            OriginalImageRenderTarget target, bool retainStandardRgbInput = false)
        {
            ArgumentNullException.ThrowIfNull(original);
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closed, this);
                if (originalStopReason is { } stopped)
                {
                    throw new OriginalImageRenderException(stopped, "original-image-owner-stopped");
                }

                cancellation.ThrowIfCancellationRequested();
                requireCurrent?.Invoke();
                identity.RequireHealthyDevice(context);
                Direct2DOriginalImageConversion.RequireCapabilities(context);
                var d = original.Description;
                var bytes = checked((long)d.Width * d.Height * 16);
                var standardSrgb = target == OriginalImageRenderTarget.StandardBgra;
                var brushSrgb = target is OriginalImageRenderTarget.BrushSrgb or OriginalImageRenderTarget.BoundedSrgbFloat;
                IccRgbProfile? profile = null;
                if (target == OriginalImageRenderTarget.ProfiledRgb)
                {
                    var parsed = IccRgbProfile.TryCreate(d.SourceColor.CopyIccBytes());
                    if (!parsed.TryGet(out profile))
                    {
                        throw new NotSupportedException(parsed.Detail);
                    }
                }

                var description = standardSrgb || brushSrgb ? DescribeOriginal(d with
                {
                    Model = ImageDeviceColorModel.Rgb,
                    OriginalGray = false,
                    SourceColor = new OriginalImageSourceColor(new ColorEncoding(SharedColorPresetCatalog.GetBuiltIn().GetDocument("bt709-d65-srgb").Reference(DefinitionScope.Catalog), new()))
                }) : DescribeOriginal(d);
                var icc = d.SourceColor.Kind == OriginalImageColorKind.EmbeddedIcc;
                var route = target is OriginalImageRenderTarget.ProfiledRgb or OriginalImageRenderTarget.BoundedSrgbFloat
                    ? null : (original as ITrustedOriginalImageLease)?.SelectRenderRoute?.Invoke(target.ToString());
                if (route is { Route: "unavailable" } unsupported)
                {
                    throw new NotSupportedException(unsupported.Reason ?? "original-image-render-unavailable");
                }

                var sharedIcc = route?.Execute as Action<ID2D1DeviceContext, object,
                    ReadOnlyMemory<ushort>, ReadOnlyMemory<ushort>, CancellationToken>;
                if (route is { Route: "common-icc" } && sharedIcc is null)
                {
                    throw new NotSupportedException("input-icc-transform-contract-differs");
                }

                var share = retainStandardRgbInput && CanShareStandardRgbInput(d);
                var sharedDescription = share ? DescribeOriginal(d) : null;
                Execution.Memory.DirectXResourceMemory.BitmapBytes(context, d.Width, d.Height, standardSrgb ? Vortice.DXGI.Format.B8G8R8A8_UNorm : Vortice.DXGI.Format.R32G32B32A32_Float);
                DirectXImageMemoryBudget.Hold? final = null, temporary = null, workspace = null;
                DirectXCompletionMarker? marker = null;
                var work = new Direct2DOriginalImageConversion();
                var failures = new List<Exception>();
                DirectXCompletedOriginalImage? result = null, reusable = null;
                var complete = false;
                try
                {
                    final = memory.Allocate(standardSrgb ? bytes / 4 : bytes, 0, source: true, capacity: identity.MemoryBudget);
                    temporary = memory.Allocate(icc ? checked(bytes * (brushSrgb ? 2 : 3)) : standardSrgb ? bytes : 0, icc ? d.SourceColor.IccByteLength : 0,
                        source: share, capacity: identity.MemoryBudget);
                    workspace = memory.Allocate(0, checked(bytes * (icc ? 2 : 1) + (icc ? d.SourceColor.IccByteLength * 2L + 4L * 1024 * 1024 : 0)), capacity: identity.MemoryBudget);
                    marker = DirectXCompletionMarker.Acquire(identity, context);
                    final.Token.CommitPhysical();
                    temporary.Token.CommitPhysical();
                    workspace.Token.CommitPhysical();
                    if (icc)
                    {
                        OriginalImageColorAdmission.RequireIcc(d, providerValidatedIcc: original is ITrustedOriginalImageLease);
                    }

                    if (sharedIcc is null)
                    {
                        work.ExecuteAccepted(context, d, original.Samples, original.SeparateAlpha, cancellation, target);
                    }
                    else
                    {
                        sharedIcc(context, (work, d), original.Samples, original.SeparateAlpha, cancellation);
                    }
                }
                catch (Exception e) { failures.Add(e is SharpGen.Runtime.SharpGenException ? new OriginalImageRenderException(OriginalImageRenderFailure.NativeConversion, "original-image-native-conversion-failed", e) : e); }
                // 準備の取り消しや失敗時も、実際に発行した処理が完了してから
                // 入力、コンテキスト、中間資源を解放する。完了を確認できない資源は隔離する。
                try
                {
                    if (work.MayHaveSubmitted)
                    {
                        if (marker is null || marker.Enqueue(Context) != CompositeFrameStatus.Success)
                        {
                            throw new InvalidOperationException("original-image-marker-enqueue");
                        }

                        var timer = System.Diagnostics.Stopwatch.StartNew();
                        CompositeFrameStatus status;
                        while ((status = OriginalCompletionUnknownForTests ? CompositeFrameStatus.Busy : marker.Poll(Context)) == CompositeFrameStatus.Busy)
                        {
                            if (timer.Elapsed >= OriginalCompletionTimeoutForTests)
                            {
                                throw new TimeoutException("original-image-marker-timeout");
                            }

                            Thread.Yield();
                        }
                        if (status != CompositeFrameStatus.Success)
                        {
                            throw new InvalidOperationException("original-image-marker-failed");
                        }
                    }
                    complete = true;
                }
                catch (Exception e)
                {
                    failures.Add(new OriginalImageRenderException(OriginalImageRenderFailure.CompletionUnknown, "original-image-gpu-completion-unknown", e));
                    originalStopReason = OriginalImageRenderFailure.CompletionUnknown;
                    returnFailures.Add(e);
                    work.Isolate();
                    final?.Token.Isolate();
                    temporary?.Token.Isolate();
                }
                if (complete && failures.Count == 0)
                {
                    try
                    {
                        cancellation.ThrowIfCancellationRequested();
                        requireCurrent?.Invoke();
                        identity.RequireHealthyDevice(context);
                        result = OwnSurface(work.DetachOutput(), ref final, description, profile);
                        if (share)
                        {
                            reusable = OwnSurface(work.DetachStandardRgbInput(), ref temporary, sharedDescription!);
                        }
                    }
                    catch (Exception e) { failures.Add(e); }
                }
                var cleanupStart = failures.Count;
                try
                {
                    work.Dispose();
                }
                catch (Exception e) { originalStopReason = OriginalImageRenderFailure.ResourceCleanup; temporary?.Token.Isolate(); failures.Add(e); }
                try
                {
                    BeforeOriginalPreparationReturnForTests?.Invoke();
                }
                catch (Exception e) { failures.Add(e); }
                if (marker is not null)
                {
                    try
                    {
                        marker.DisposeImagePreparation();
                    }
                    catch (Exception e) { failures.Add(e); }
                }

                Return(workspace, failures);
                Return(temporary, failures);
                Return(final, failures);
                returnFailures.AddRange(failures.Skip(cleanupStart));
                if (failures.Count == 0)
                {
                    return (result!, reusable);
                }

                Return(reusable, failures);
                Return(result, failures);
                Throw(failures, cancellation);
                return default;

                DirectXCompletedOriginalImage OwnSurface(ID2D1Bitmap1 bitmap, ref DirectXImageMemoryBudget.Hold? memoryHold,
                    SourceRgbDescription sourceDescription, IccRgbProfile? iccProfile = null)
                {
                    try
                    {
                        references = checked(references + 1);
                        try
                        {
                            BeforeOriginalSurfaceForTests?.Invoke();
                            var held = new DirectXCompletedOriginalImage(bitmap, memoryHold!, ReleaseOriginal, sourceDescription, d, identity, context, iccProfile);
                            memoryHold = null;
                            return held;
                        }
                        catch { Release(); throw; }
                    }
                    catch (Exception primary)
                    {
                        try
                        {
                            bitmap.Dispose();
                        }
                        catch (Exception cleanup) { returnFailures.Add(cleanup); throw new AggregateException(primary, cleanup); }
                        throw;
                    }
                }
            }
        }
    }
}
