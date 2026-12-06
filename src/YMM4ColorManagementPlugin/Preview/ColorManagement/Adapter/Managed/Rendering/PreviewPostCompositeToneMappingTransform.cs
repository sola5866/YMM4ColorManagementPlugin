using System.Runtime.ExceptionServices;
using System.Runtime.CompilerServices;
using Vortice.Direct2D1;
using YukkuriMovieMaker.Commons;
using YMM4ColorManagementPlugin.Preview.Planning.ToneMapping;

namespace YMM4ColorManagementPlugin.Preview.ColorManagement.Adapter.Managed.Rendering
{
    // 合成後の HDR シーンに対するトーンマッピングを担当する。
    // モニター ICC と Windows 管理の提示経路へ分岐する前に適用し、
    // 後段ではトーン手法を選び直さず、受け取った線形 BT.2020 を表示条件に合わせて変換する。
    internal static class PreviewPostCompositeToneMappingTransform
    {
        private static readonly ConditionalWeakTable<object, State<WindowsManagedPreviewShader, ID2D1Image>> States = new();

        public static bool TryTransform(
            object timelineSource,
            ID2D1Image input,
            PreviewToneMappingPlan plan,
            object graphicsDevices,
            out ID2D1Image output, bool requiresFloat32 = false)
        {
            output = input;
            var devices = graphicsDevices as IGraphicsDevicesAndContext;
            if (devices is null)
            {
                return false;
            }

            if (!plan.Apply)
            {
                Dispose(timelineSource);
                return false;
            }

            var context = devices.DeviceContext;
            if (!States.TryGetValue(timelineSource, out var state) ||
                !state.Matches(plan, context.NativePointer, requiresFloat32))
            {
                Dispose(timelineSource);
                state = new State<WindowsManagedPreviewShader, ID2D1Image>(
                    plan,
                    () => new WindowsManagedPreviewShader(devices),
                    shader =>
                    {
                        if (requiresFloat32)
                        {
                            WindowsD2D1FloatPrecision.RequireFloat32(shader, context);
                        }
                        else
                        {
                            WindowsD2D1FloatPrecision.SetHighestSupported(shader, context);
                        }
                    },
                    static shader => shader.Output,
                    static (shader, value) => shader.ConfigurePostComposite(value),
                    static (shader, input) => shader.SetInput(0, input, true),
                    context.NativePointer,
                    requiresFloat32);
                States.Add(timelineSource, state);
            }
            state.Configure(plan);
            state.Attach(input);
            output = state.Output;
            return true;
        }

        public static void Dispose(object timelineSource)
        {
            if (!States.TryGetValue(timelineSource, out var state))
            {
                return;
            }

            States.Remove(timelineSource);
            try
            {
                state.Dispose();
            }
            catch { PreviewNativeIsolation.Retain(state.TakeNativeResources()); throw; }
        }

        internal static SharpGen.Runtime.ComObject[] TakeNativeResources(object owner)
        {
            if (!States.TryGetValue(owner, out var state))
            {
                return [];
            }

            States.Remove(owner);
            return state.TakeNativeResources();
        }

        public static void DetachInput(object resourceOwner)
        {
            if (States.TryGetValue(resourceOwner, out var state))
            {
                state.DetachInput();
            }
        }

        // 型引数で GPU を使わない生成失敗の試験にも、同じ所有権の実装を使える。
        // 生成関数が正常に返した資源はここで引き取る。返す前の失敗時は生成側が解放する。
        // 入力画像は借用する。
        internal sealed class State<TShader, TImage> : IDisposable
            where TShader : class, IDisposable
            where TImage : class, IDisposable
        {
            private readonly TShader? shader;
            private readonly TImage? output;
            private readonly Action<TShader, PreviewToneMappingPlan> configure;
            private readonly Action<TShader, TImage?> setInput;
            private readonly nint resourceContext;
            private readonly bool requiresFloat32;
            private string generationKey;
            private int disposed;
            private int nativeTransferred;

            internal State(
                PreviewToneMappingPlan plan,
                Func<TShader> createShader,
                Action<TShader> setPrecision,
                Func<TShader, TImage> getOutput,
                Action<TShader, PreviewToneMappingPlan> configure,
                Action<TShader, TImage?> setInput,
                nint resourceContext = default,
                bool requiresFloat32 = false)
            {
                this.configure = configure;
                this.setInput = setInput;
                this.resourceContext = resourceContext;
                this.requiresFloat32 = requiresFloat32;
                generationKey = plan.GenerationKey;
                try
                {
                    shader = createShader() ?? throw new InvalidOperationException("Common tone shader creation returned null.");
                    // SDR の提示変換に渡すまでは、共通変換の中間結果を浮動小数点精度で保つ。
                    setPrecision(shader);
                    output = getOutput(shader) ?? throw new InvalidOperationException("Common tone output creation returned null.");
                    Configure(plan);
                }
                catch (Exception initializationFailure)
                {
                    try
                    {
                        Dispose();
                    }
                    catch (Exception cleanupFailure)
                    {
                        throw new AggregateException(
                            "Common tone initialization and rollback failed.",
                            initializationFailure, cleanupFailure);
                    }
                    throw;
                }
            }

            public TImage Output => output!;
            public bool Matches(PreviewToneMappingPlan plan, nint candidateContext = default, bool candidateRequiresFloat32 = false) =>
                generationKey == plan.GenerationKey &&
                resourceContext == candidateContext &&
                requiresFloat32 == candidateRequiresFloat32;
            public void Configure(PreviewToneMappingPlan plan)
            {
                generationKey = plan.GenerationKey;
                configure(shader!, plan);
            }
            public void Attach(TImage input)
            {
                if (!ReferenceEquals(input, output))
                {
                    setInput(shader!, input);
                }
            }
            public void DetachInput()
            {
                if (Volatile.Read(ref disposed) == 0)
                {
                    setInput(shader!, null);
                }
            }
            internal SharpGen.Runtime.ComObject[] TakeNativeResources()
            {
                if (Interlocked.Exchange(ref nativeTransferred, 1) != 0)
                {
                    return [];
                }

                Interlocked.Exchange(ref disposed, 1);
                return new IDisposable?[] { output, shader }.OfType<SharpGen.Runtime.ComObject>()
                    .Where(static value => value.NativePointer != 0).ToArray();
            }
            public void Dispose()
            {
                if (Interlocked.Exchange(ref disposed, 1) != 0)
                {
                    return;
                }

                List<Exception>? failures = null;
                void Attempt(Action release)
                {
                    try
                    {
                        release();
                    }
                    catch (Exception ex) { (failures ??= []).Add(ex); }
                }
                // 巻き戻しを含め、終了時のコールバックより先に資源の所有権を確保する。
                if (shader is not null)
                {
                    Attempt(() => setInput(shader, null));
                }

                if (output is not null)
                {
                    Attempt(output.Dispose);
                }

                if (shader is not null)
                {
                    Attempt(shader.Dispose);
                }

                if (failures is not null)
                {
                    PreviewNativeIsolation.Retain(TakeNativeResources());
                }

                if (failures?.Count == 1)
                {
                    ExceptionDispatchInfo.Capture(failures[0]).Throw();
                }

                if (failures?.Count > 1)
                {
                    throw new AggregateException("Common tone cleanup failed.", failures);
                }
            }
        }
    }
}
