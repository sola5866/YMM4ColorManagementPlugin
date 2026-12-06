using SharpGen.Runtime;
using Vortice.Direct3D11;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership;
using YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Direct3D11
{
    // セッションの既存スロットが、シェーダーとテーブルのリース、および専用の可変コンテキスト状態を所有する。
    // 呼び出し側は既存の両ゲート内で空きスロットを予約する。画像は引き続きフレームが所有する。
    internal sealed class ColorEncodingSlotResources(DirectXFrameIdentityOwner? immutableOwner = null) : IDisposable
    {
        private ColorEncodingResources? resources;
        // 実行資源のない変更不可の準備結果。既存スロットの一つのシェーダー所有者に紐付ける。
        private GpuEncodingProgram? preparedProgram;
        private nint preparedDevice;
        private long preparedGeneration;
        private ColorEncodingResources.ExecutionOptions preparedOptions;
        private bool faulted;
        internal int CreationCount
        {
            get; private set;
        }
        internal int FullKeyPreparationCountForTests
        {
            get; private set;
        }
        internal Action? BeforeDisposeForTests
        {
            get; set;
        }
        internal ColorEncodingResources Acquire(ID3D11Device1 device, long generation,
            GpuEncodingProgram program, ColorEncodingDirection direction, bool identity = false, bool validationOnly = false, bool normalizeTransparentAlpha = false, bool drawingScan = false, NumericPixelPolicy numericPolicy = NumericPixelPolicy.Strict, bool inlineRecovery = false,
            ColorEncodingNumericStorage numericStorage = ColorEncodingNumericStorage.Legacy16)
        {
            RequireReusable();
            var options = new ColorEncodingResources.ExecutionOptions(direction, identity, validationOnly, normalizeTransparentAlpha, drawingScan, numericPolicy, inlineRecovery, numericStorage);
            if (resources is not null && preparedDevice == device.NativePointer && preparedGeneration == generation
                && preparedOptions == options
                && ReferenceEquals(preparedProgram, program))
            {
                return resources;
            }

            FullKeyPreparationCountForTests++;
            var prepared = ColorEncodingResources.PrepareExecution(device, generation, program, options);
            var key = prepared.Key;
            if (resources is not null)
            {
                resources.RequireReusable();
                if (resources.CacheKey == key)
                {
                    Remember();
                    return resources;
                }
                Dispose(); // 置き換え時の後片付けに失敗しても、古いフィールドと解放されていないラッパーを保持する。
            }
            resources = ColorEncodingResources.Create(device, generation, program,
                direction, identity, validationOnly: validationOnly, normalizeTransparentAlpha: normalizeTransparentAlpha, drawingScan: drawingScan, numericPolicy: numericPolicy, inlineRecovery: inlineRecovery, numericStorage: numericStorage, prepared: prepared, immutableOwner: immutableOwner);
            CreationCount++;
            Remember();
            return resources;
            void Remember()
            {
                preparedOptions = options;
                preparedProgram = program;
                preparedDevice = device.NativePointer;
                preparedGeneration = generation;
            }
        }
        internal ComObject[] GetNativeForIsolation() => resources?.GetNativeForIsolation() ?? [];
        internal void RequireReusable()
        {
            if (faulted)
            {
                throw new InvalidOperationException("color-encoding-cache-cleanup-unknown");
            }

            resources?.RequireReusable();
        }
        internal void IsolateMemory() => resources?.IsolateMemory();
        internal void DetachAfterIsolation()
        {
            resources?.DetachAfterIsolation();
            resources = null;
            preparedProgram = null;
        }
        public void Dispose()
        {
            if (resources is null)
            {
                return;
            }

            try
            {
                RequireReusable();
                BeforeDisposeForTests?.Invoke();
                resources.Dispose();
                resources = null;
                preparedProgram = null;
            }
            catch { faulted = true; throw; }
        }
    }

}
