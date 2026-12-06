using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Windows;
using HarmonyLib;
using YMM4ColorManagementPlugin.Integration.FileWriter.Adapters;
using YMM4ColorManagementPlugin.Integration.FileWriter.FrameDelivery;
using YukkuriMovieMaker.Plugin.FileWriter;
using YukkuriMovieMaker.Plugin;
using YukkuriMovieMaker.Project;
using YMM4ColorManagementPlugin.ColorPipeline.Export.Execution;
using YMM4ColorManagementPlugin.ColorPipeline.Export.Negotiation;
using YMM4ColorManagementPlugin.ColorPipeline.Projects;
using YMM4ColorManagementPlugin.Integration.FileWriter;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.Rendering.DirectX;
using YMM4ColorManagementPlugin.PluginApi.FileWriter;
using YMM4ColorManagementPlugin.Rendering.DirectX.Adapters;

namespace YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.FileWriter
{
    internal sealed partial class NativeWriterConnection
    {
        private static readonly ConditionalWeakTable<WriterSession, WriterNativeFacade> nativeFacades = new();
        private static readonly System.Collections.Concurrent.ConcurrentBag<IVideoFileWriter> failedWriterReturns = new();
        private MethodInfo viewFactoryCallback = null!, writerFactoryCallback = null!;
        internal static MethodBase ResolveWriterFactoryCallsite() => NativeDelegateResolver.Body(ResolveTargets().Create);
        internal static MethodInfo ResolveWriterViewCallsite()
        {
            var vm = typeof(Project).Assembly.GetType("YukkuriMovieMaker.ViewModels.Mp4ConfigViewModel", true)!;
            var constructor = vm.GetConstructors().Single();
            var call = typeof(IVideoFileWriterPlugin).GetMethod(nameof(IVideoFileWriterPlugin.GetVideoConfigView))!;
            return NativeDelegateResolver.UniqueTarget(constructor, candidate => NativeDelegateResolver.Instructions(candidate).Count(c => c.Calls(call)) == 1, "Writer settings view");
        }
        private void InstallWriterFactories()
        {
            var view = ResolveWriterViewCallsite();
            var writer = ResolveWriterFactoryCallsite();
            NativeDelegateResolver.RequireUnpatched(view);
            CreateFactoryCallbacks();
            Patch(view, typeof(NativeWriterConnection).GetMethod(nameof(RewriteViewFactory), BindingFlags.Static | BindingFlags.NonPublic)!, "transpiler");
            Patch(writer, typeof(NativeWriterConnection).GetMethod(nameof(RewriteWriterFactory), BindingFlags.Static | BindingFlags.NonPublic)!, "transpiler");
        }
        private static IEnumerable<CodeInstruction> RewriteViewFactory(IEnumerable<CodeInstruction> instructions) => RewriteFactory(instructions, true);
        private static IEnumerable<CodeInstruction> RewriteWriterFactory(IEnumerable<CodeInstruction> instructions) => RewriteFactory(instructions, false);
        private static IEnumerable<CodeInstruction> RewriteFactory(IEnumerable<CodeInstruction> instructions, bool view)
        {
            var method = typeof(IVideoFileWriterPlugin).GetMethod(view ? nameof(IVideoFileWriterPlugin.GetVideoConfigView) : nameof(IVideoFileWriterPlugin.CreateVideoFileWriter))!;
            var codes = instructions.Select(c => new CodeInstruction(c)).ToArray();
            var calls = codes.Where(c => c.Calls(method)).ToArray();
            if (calls.Length != 1)
            {
                throw new NotSupportedException("Native Writer factory call count changed.");
            }

            lock (ownersGate)
            {
                calls[0].operand = view ? active!.viewFactoryCallback : active!.writerFactoryCallback;
            }

            calls[0].opcode = OpCodes.Call;
            return codes;
        }
        private void CreateFactoryCallbacks()
        {
            var callbacks = AssemblyBuilder.DefineDynamicAssembly(new("WriterFactoryCallbacks_" + binding), AssemblyBuilderAccess.RunAndCollect)
                .DefineDynamicModule("Callbacks").DefineType("Callbacks", TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed);
            var viewType = typeof(Func<IVideoFileWriterPlugin, string, VideoInfo, int, UIElement>);
            var writerType = typeof(Func<IVideoFileWriterPlugin, string, VideoInfo, IVideoFileWriter>);
            void Emit(string name, Type signature, Type result, Type[] parameters)
            {
                var field = callbacks.DefineField(name, signature, FieldAttributes.Public | FieldAttributes.Static);
                var method = callbacks.DefineMethod("Invoke" + name, MethodAttributes.Public | MethodAttributes.Static, result, parameters);
                var il = method.GetILGenerator();
                il.Emit(OpCodes.Ldsfld, field);
                for (var i = 0; i < parameters.Length; i++)
                {
                    il.Emit(OpCodes.Ldarg, i);
                }

                il.Emit(OpCodes.Callvirt, signature.GetMethod("Invoke")!);
                il.Emit(OpCodes.Ret);
            }
            Emit("View", viewType, typeof(UIElement), [typeof(IVideoFileWriterPlugin), typeof(string), typeof(VideoInfo), typeof(int)]);
            Emit("Writer", writerType, typeof(IVideoFileWriter), [typeof(IVideoFileWriterPlugin), typeof(string), typeof(VideoInfo)]);
            var created = callbacks.CreateType()!;
            var exact = binding;
            created.GetField("View")!.SetValue(null, new Func<IVideoFileWriterPlugin, string, VideoInfo, int, UIElement?>((plugin, name, info, length) =>
            {
                var owner = Enter(exact);
                try
                {
                    return owner.CreateSettingsView(plugin, name, info, length);
                }
                finally { owner.Exit(); }
            }));
            created.GetField("Writer")!.SetValue(null, new Func<IVideoFileWriterPlugin, string, VideoInfo, IVideoFileWriter>((plugin, path, info) =>
            {
                var owner = Enter(exact);
                try
                {
                    return owner.CreateWriter(plugin, path, info);
                }
                finally { owner.Exit(); }
            }));
            viewFactoryCallback = created.GetMethod("InvokeView")!;
            writerFactoryCallback = created.GetMethod("InvokeWriter")!;
        }
        private bool IsSelectionCurrent(IVideoFileWriterPlugin plugin, object adapter, VideoInfo info, ProjectOwnerHandle project)
        {
            lock (gate)
            {
                if (closing)
                {
                    return false;
                }
            }

            var snapshot = host.Registry.CaptureSnapshot();
            return ReferenceEquals(snapshot.Host, host.Api) && snapshot.HostGeneration == host.Generation
                && PluginLoader.VideoFileWriterPlugins.Any(value => ReferenceEquals(value, plugin))
                && ReferenceEquals(SelectedWriterAdapter.FindWriter(plugin.GetType()), adapter)
                && host.Policies.TryGetProjectOwner(host.Identities.Get(info), out var current) && ReferenceEquals(current, project);
        }
        private UIElement? CreateSettingsView(IVideoFileWriterPlugin plugin, string name, VideoInfo info, int length)
        {
            var selected = SelectedWriterAdapter.FindWriter(plugin.GetType());
            if (selected is null)
            {
                return plugin.GetVideoConfigView(name, info, length);
            }

            if (!host.Projects.TryGetOwner(info, out var project))
            {
                throw new InvalidOperationException("Writer Project correspondence absent.");
            }

            var contextOpen = true;
            void Require()
            {
                lock (gate)
                {
                    if (!contextOpen || closing)
                    {
                        throw new InvalidOperationException("Writer settings context closed.");
                    }
                }

                if (!IsSelectionCurrent(plugin, selected, info, project!))
                {
                    throw new InvalidOperationException("Writer settings context closed.");
                }
            }
            var context = new VideoFileWriterSettingsContext(Require,
                () => WriterInputAgreement.CreateProjectColorContext(host.Projects.CaptureOperation(project!, info, [info])));
            UIElement? view = null;
            try
            {
                Require();
                view = (UIElement?)SelectedWriterAdapter.Invoke(selected, plugin, nameof(IColorManagedVideoFileWriterAdapter<IVideoFileWriterPlugin>.GetVideoConfigView), [plugin, name, info, length, context]);
                Require();
                if (view is not null)
                {
                    return view;
                }

                lock (gate)
                {
                    contextOpen = false;
                }

                return plugin.GetVideoConfigView(name, info, length);
            }
            catch (Exception primary)
            {
                lock (gate)
                {
                    contextOpen = false;
                }

                if (view is IDisposable disposable)
                {
                    try
                    {
                        disposable.Dispose();
                    }
                    catch (Exception cleanup) { throw new AggregateException(primary, cleanup); }
                }

                throw;
            }
        }
        private IVideoFileWriter CreateWriter(IVideoFileWriterPlugin plugin, string path, VideoInfo info)
        {
            var connected = TryCreateManagedWriter(plugin, path, info);
            if (connected is not null)
            {
                return AttachWriter(connected, plugin, info);
            }

            var standard = plugin.CreateVideoFileWriter(path, info);
            return standard is IColorVideoFileWriter
                && host.Exports.TryGetCurrent(out _) ? AttachWriter(standard, plugin, info) : standard;
        }

        internal IVideoFileWriter? TryCreateManagedWriter(IVideoFileWriterPlugin plugin, string path, VideoInfo info)
        {
            if (!host.Exports.TryGetCurrent(out var operation)
                || SelectedWriterAdapter.FindWriter(plugin.GetType()) is not { } selected)
            {
                return null;
            }

            if (!host.Projects.TryGetOwner(info, out var project) || !ReferenceEquals(operation.ProjectOwner, project)
                || !IsSelectionCurrent(plugin, selected, info, project!))
            {
                throw new InvalidOperationException("Writer output does not match its selected project and plugin.");
            }

            return (IVideoFileWriter?)SelectedWriterAdapter.Invoke(selected, plugin,
                nameof(IColorManagedVideoFileWriterAdapter<IVideoFileWriterPlugin>.CreateVideoFileWriter), [plugin, path, info])
                ?? throw new InvalidOperationException("Writer adapter returned no writer.");
        }

        private IVideoFileWriter AttachWriter(IVideoFileWriter native, IVideoFileWriterPlugin plugin, VideoInfo info)
        {
            TimelineRgbSpace input;
            ProjectOwnerHandle? project;
            TypedWriterReceiver receiver;
            try
            {
                if (!host.Projects.TryGetOwner(info, out project) ||
                    !ReferenceEquals(host.Exports.RequireCurrentOperation().Frozen.ProjectOwner, project))
                {
                    throw new InvalidOperationException("Writer frozen Project differs.");
                }

                if (!PluginLoader.VideoFileWriterPlugins.Any(value => ReferenceEquals(value, plugin)))
                {
                    throw new InvalidOperationException("The writer plugin was not selected by YMM4.");
                }

                PluginApiContract.RequireCompatibleAssembly(native.GetType());
                if (native is not IColorVideoFileWriter writer)
                {
                    throw new NotSupportedException("A managed Writer must implement IColorVideoFileWriter.");
                }

                input = writer.VideoInput;
                if (!Enum.IsDefined(input))
                {
                    throw new NotSupportedException("The Writer input must be Timeline or ProjectOutput.");
                }

                receiver = TypedWriterReceiver.For(writer, input);
            }
            catch (Exception primary)
            {
                try
                {
                    native.Dispose();
                }
                catch (Exception cleanup) { failedWriterReturns.Add(native); throw new AggregateException(primary, cleanup); }
                throw;
            }
            // 呼び出し時に所有権を渡す。Attach に失敗した場合も受け取った側で後片付けする。
            var member = host.Identities.Get(info);
            var session = host.Exports.AttachCurrentWriter(receiver, info.Width, info.Height, () => IsWriterCurrent(info, project!),
                savesOnDispose: false, useProjectOutput: input == TimelineRgbSpace.ProjectOutput,
                withCurrentProject: accept => host.Policies.WithCurrentProject(member, project!, accept),
                resourceMemory: host.Api as IResourceMemoryHost);
            var facade = new WriterNativeFacade(native, session, receiver);
            nativeFacades.Add(session, facade);
            return facade;
        }

        private bool IsWriterCurrent(VideoInfo info, ProjectOwnerHandle project)
        {
            lock (gate)
            {
                if (closing)
                {
                    return false;
                }
            }

            return host.Policies.TryGetProjectOwner(host.Identities.Get(info), out var exact)
                && ReferenceEquals(exact, project);
        }
    }
}
