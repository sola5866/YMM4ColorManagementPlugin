using SharpGen.Runtime;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Direct3D11;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Retirement;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership;
using YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Frames
{
    // このハンドルが保持するのは非公開の変更不可ノードの資源だけ。入力フレームの依存は
    // ルートの集約側が管理し、公開フレームや UpdateGraph の権限は付与しない。
    internal sealed class DirectXWorkingGraphNode : IDirectXFrameNativeStorage
    {
        internal static Action<string>? BeforeCreateStageForTests;
        private readonly Owner owner;
        private bool closed;
        private DirectXWorkingGraphNode(Owner owner)
        {
            this.owner = owner;
        }
        internal static DirectXWorkingGraphNode Create(DirectXFrameIdentityOwner identity, ID2D1DeviceContext context,
            GpuEncodingProgram program, ID2D1Image input, ColorEncodingDrawing.PreparedProgram? prepared = null, ColorEncodingDrawing.Registration? registration = null)
        {
            if (!identity.IsCurrent(context) || input.NativePointer == 0 || !ColorEncodingConversionProgram.CanDraw(program)
                || prepared is not null && !prepared.Matches(program, ColorEncodingDirection.Encode, true, ColorEncodingNumericStorage.Rgb32))
            {
                throw new InvalidOperationException("Working node requires a current supported native RGB graph.");
            }

            if (registration is not null && (prepared is null || !registration.Matches(context, identity.Stamp, prepared)))
            {
                throw new InvalidOperationException("Working registration does not match its current context/program.");
            }

            return new(new Owner(context, program, input, prepared, registration));
        }
        internal ID2D1Image RetainImage()
        {
            lock (owner.Gate)
            {
                ObjectDisposedException.ThrowIf(closed || owner.Isolated, this);
                return owner.Output!.QueryInterface<ID2D1Image>();
            }
        }
        internal DirectXWorkingGraphNode Retain()
        {
            lock (owner.Gate)
            {
                ObjectDisposedException.ThrowIf(closed || owner.Isolated, this);
                owner.References++;
                return new(owner);
            }
        }
        public void Dispose()
        {
            lock (owner.Gate)
            {
                if (closed)
                {
                    return;
                }

                closed = true;
                if (--owner.References != 0 || owner.Isolated)
                {
                    return;
                }

                var errors = owner.ReturnAll();
                if (errors.Count != 0)
                {
                    owner.Isolate();
                    throw new AggregateException("Working node native return failed.", errors);
                }
            }
        }
        public void Isolate()
        {
            lock (owner.Gate)
            {
                if (closed)
                {
                    return;
                }

                owner.Isolate();
                closed = true;
                owner.References--;
            }
        }
        private sealed class Owner
        {
            internal readonly object Gate = new();
            internal int References = 1;
            internal bool Isolated;
            internal ColorEncodingDrawing? Drawing;
            internal ID2D1Image? Input, Output;
            internal Owner(ID2D1DeviceContext context, GpuEncodingProgram program, ID2D1Image input, ColorEncodingDrawing.PreparedProgram? prepared, ColorEncodingDrawing.Registration? registration)
            {
                try
                {
                    BeforeCreateStageForTests?.Invoke("input");
                    Input = input.QueryInterface<ID2D1Image>();
                    BeforeCreateStageForTests?.Invoke("drawing");
                    Drawing = registration?.Lend(context, "internal-working-graph") ?? prepared?.CreateDrawing(context, "internal-working-graph") ?? new(context, program, ColorEncodingDirection.Encode, "internal-working-graph", true, ColorEncodingNumericStorage.Rgb32);
                    BeforeCreateStageForTests?.Invoke("bind");
                    Drawing.Effect.SetInput(0, Input, true);
                    BeforeCreateStageForTests?.Invoke("output");
                    Output = Drawing.Effect.Output;
                }
                catch (Exception failure)
                {
                    var errors = ReturnAll();
                    if (errors.Count != 0)
                    {
                        Isolate();
                        errors.Insert(0, failure);
                        throw new AggregateException("Unsubmitted Working node acquisition/return failed.", errors);
                    }
                    throw;
                }
            }
            internal List<Exception> ReturnAll()
            {
                var errors = new List<Exception>();
                try
                {
                    Output?.Dispose();
                    Output = null;
                }
                catch (Exception error) { errors.Add(error); }
                try
                {
                    Drawing?.Dispose();
                }
                catch (Exception error) { errors.Add(error); }
                try
                {
                    Input?.Dispose();
                    Input = null;
                }
                catch (Exception error) { errors.Add(error); }
                if (errors.Count == 0)
                {
                    try
                    {
                        Drawing?.ReturnRegistration();
                        Drawing = null;
                    }
                    catch (Exception error) { errors.Add(error); }
                }

                return errors;
            }
            internal void Isolate()
            {
                if (Isolated)
                {
                    return;
                }

                Drawing?.IsolateRegistration();
                var native = new List<ComObject>();
                if (Output is { NativePointer: not 0 })
                {
                    native.Add(Output);
                }

                if (Input is { NativePointer: not 0 })
                {
                    native.Add(Input);
                }

                if (Drawing is not null)
                {
                    native.AddRange(Drawing.GetNativeForIsolation());
                }

                if (native.Count != 0)
                {
                    NativeResourceIsolation.Retain(native);
                }

                Output = Input = null;
                Drawing = null;
                Isolated = true;
            }
        }
    }
}
