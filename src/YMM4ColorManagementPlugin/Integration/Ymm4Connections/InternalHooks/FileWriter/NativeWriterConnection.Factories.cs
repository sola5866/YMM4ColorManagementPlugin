using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Windows;
using HarmonyLib;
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
using ProjectOutputIntent = YMM4ColorManagementPlugin.PluginApi.FileWriter.ProjectOutputIntent;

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
        [ThreadStatic]
        private static SettingsBinding? creatingView;

        private sealed class SettingsBinding(NativeWriterConnection owner, IVideoFileWriterPlugin plugin,
            VideoInfo info, ProjectOwnerHandle project)
        {
            private readonly int thread = Environment.CurrentManagedThreadId;
            private bool closed;

            internal bool Matches(NativeWriterConnection caller, IVideoFileWriterPlugin target, VideoInfo video)
                => ReferenceEquals(owner, caller) && ReferenceEquals(plugin, target) && ReferenceEquals(info, video);

            internal void Close() => closed = true;

            private bool Current()
            {
                var host = owner.host;
                var snapshot = host.Registry.CaptureSnapshot();
                return !closed && ReferenceEquals(snapshot.Host, host.Api) && snapshot.HostGeneration == host.Generation
                    && PluginLoader.VideoFileWriterPlugins.Any(value => ReferenceEquals(value, plugin))
                    && owner.IsWriterCurrent(info, project);
            }

            internal ColorResult<ProjectOutputIntent> Read()
            {
                if (thread != Environment.CurrentManagedThreadId)
                {
                    return ColorResult<ProjectOutputIntent>.FromStatus(ColorStatus.WrongThread);
                }

                if (Current())
                {
                    try
                    {
                        var operation = owner.host.Projects.CaptureOperation(project, info, [info]);
                        var intent = TypedWriterReceiver.DescribeOutput(WriterInputAgreement.CreateProjectColorContext(operation));
                        if (Current())
                        {
                            return ColorResult<ProjectOutputIntent>.Ok(intent);
                        }
                    }
                    catch (InvalidOperationException) when (!Current()) { }
                    catch (NotSupportedException) { return ColorResult<ProjectOutputIntent>.FromStatus(ColorStatus.Unsupported); }
                }

                return ColorResult<ProjectOutputIntent>.FromStatus(ColorStatus.StaleUpdate);
            }
        }

        internal ColorResult<Func<ColorResult<ProjectOutputIntent>>> BindProjectOutput(IVideoFileWriterPlugin plugin, VideoInfo info)
            => creatingView is { } binding && binding.Matches(this, plugin, info)
                ? ColorResult<Func<ColorResult<ProjectOutputIntent>>>.Ok(binding.Read)
                : ColorResult<Func<ColorResult<ProjectOutputIntent>>>.FromStatus(ColorStatus.WrongSource);

        private UIElement? CreateSettingsView(IVideoFileWriterPlugin plugin, string name, VideoInfo info, int length)
        {
            var previous = creatingView;
            var binding = host.Projects.TryGetOwner(info, out var project) ? new SettingsBinding(this, plugin, info, project!) : null;
            creatingView = binding;
            try
            {
                var view = plugin.GetVideoConfigView(name, info, length);
                if (binding is not null && view is FrameworkElement element)
                {
                    element.Unloaded += (_, _) => binding.Close();
                }
                else
                {
                    binding?.Close();
                }
                return view;
            }
            catch
            {
                binding?.Close();
                throw;
            }
            finally { creatingView = previous; }
        }

        private IVideoFileWriter CreateWriter(IVideoFileWriterPlugin plugin, string path, VideoInfo info)
        {
            var standard = plugin.CreateVideoFileWriter(path, info);
            return standard is IColorVideoFileWriter && host.Exports.TryGetCurrent(out _)
                ? AttachWriter(standard, plugin, info) : standard;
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

                receiver = TypedWriterReceiver.For(writer, input, info.FPS);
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
                withCurrentProject: accept => host.Policies.WithCurrentProject(member, project!, accept));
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
