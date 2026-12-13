using YMM4ColorManagementPlugin.PluginApi.Bindings;
using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Retirement;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Transforms
{
    internal static class DirectXFrameAccess
    {
        internal static void BorrowComposite(ICompositeFrameReadScope scope, ID2D1DeviceContext context, Action<ID2D1Image, ID2D1Image> callback)
        {
            ArgumentNullException.ThrowIfNull(scope);
            ArgumentNullException.ThrowIfNull(context);
            ArgumentNullException.ThrowIfNull(callback);
            var input = scope.Input;
            if (scope is not ICompositeFrameNativeReadScope issued || !issued.IsCurrent ||
                issued.NativeRetirement is not DirectXFrameRetirement consumer || !consumer.MatchesRoot(input, context) ||
                consumer.Frame != issued.Frame || consumer.Context != scope.Context || consumer.Context != ((IFrameNativeReadAuthority)issued).Context || !FrameBorrow.Matches(scope.Info.Info, input.Info))
            {
                throw new InvalidOperationException("Composite native borrow requires its issued current scope and exact acquired root consumer.");
            }
            // 登録済みのルート利用者を通じて借用すると、対応する EndDraw とクエリがこの利用もカバーする。
            // 追跡されない Retain やヘッダーだけの借用では、この完了を確認できない。
            consumer.BorrowRoot((image, layout) =>
            {
                callback(image, layout);
                if (!issued.IsCurrent || !FrameBorrow.Matches(scope.Info.Info, input.Info))
                {
                    throw new InvalidOperationException("Composite root scope closed during native evaluation.");
                }
            });
        }
        internal static void BorrowManagedInput(IManagedEffectTransaction borrowed, ID2D1DeviceContext context, DirectXNativeConsumerHold consumer, Action<ID2D1Image, ID2D1Image> callback)
        {
            ArgumentNullException.ThrowIfNull(borrowed);
            ArgumentNullException.ThrowIfNull(consumer);
            ArgumentNullException.ThrowIfNull(callback);
            borrowed.Cancellation.ThrowIfCancellationRequested();
            if (borrowed is not IFrameUpdateReadAuthority authority || borrowed.Input is not DirectXFrameInputLease input
                || !consumer.Matches(input, authority))
            {
                throw new InvalidOperationException("Managed native input has no exact issued Update scope.");
            }

            var header = input.Info;
            if (header.Frame != authority.Frame || header.Context != authority.Context || !authority.IsCurrent)
            {
                borrowed.Cancellation.ThrowIfCancellationRequested();
                throw new InvalidOperationException("Managed native input differs from its current transaction.");
            }
            consumer.Borrow(context, (image, layout) =>
            {
                callback(image, layout);
                borrowed.Cancellation.ThrowIfCancellationRequested();
                if (!authority.IsCurrent || !FrameBorrow.Matches(header, input.Info))
                {
                    borrowed.Cancellation.ThrowIfCancellationRequested();
                    throw new InvalidOperationException("Managed native input closed or changed during evaluation.");
                }
            });
        }
        internal static void BorrowRoot(FrameDrawBatch borrowed, ID2D1DeviceContext context, DirectXRootDrawRetirement consumer, Action<ID2D1Image, ID2D1Image> callback)
            => BorrowRoot(borrowed, context, consumer.NativeHold, callback);
        internal static void BorrowRoot(FrameDrawBatch borrowed, ID2D1DeviceContext context, DirectXNativeConsumerHold consumer, Action<ID2D1Image, ID2D1Image> callback)
        {
            ArgumentNullException.ThrowIfNull(borrowed);
            ArgumentNullException.ThrowIfNull(consumer);
            if (!consumer.Matches(borrowed.Root, borrowed.ReadAuthority)
                || !FrameBorrow.Matches(borrowed.RootHeader, consumer.Info))
            {
                throw new InvalidOperationException("Foreign native consumer root or CPU authority.");
            }

            consumer.Borrow(context, (image, layout) =>
            {
                callback(image, layout);
                borrowed.RevalidateBorrowedFacts();
                if (!borrowed.ReadAuthority.IsCurrent)
                {
                    throw new InvalidOperationException("Root CPU read closed during native consumer access.");
                }
            });
        }
        internal static void BorrowRoot(FrameDrawBatch borrowed, ID2D1DeviceContext context, Action<ID2D1Image, ID2D1Image> callback)
        {
            ArgumentNullException.ThrowIfNull(borrowed);
            if (borrowed.Root is not DirectXFrameInputLease input || !FrameBorrow.Matches(borrowed.RootHeader, input.Info))
            {
                throw new InvalidOperationException("Root has no matching Rendering-native input payload.");
            }

            input.Borrow(context, borrowed.ReadAuthority, (image, layout) =>
            {
                callback(image, layout);
                borrowed.RevalidateBorrowedFacts();
                if (!borrowed.ReadAuthority.IsCurrent)
                {
                    throw new InvalidOperationException("Root CPU read closed during native access.");
                }
            });
        }
    }
}
