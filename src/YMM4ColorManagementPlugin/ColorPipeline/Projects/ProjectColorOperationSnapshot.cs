using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.FileWriter;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.ColorPipeline.Effects;
using YMM4ColorManagementPlugin.ColorPipeline.Input.Placement;

namespace YMM4ColorManagementPlugin.ColorPipeline.Projects
{
    // 一回の操作が借りる値と、標準シーンに対応する識別子を保持する。描画資源は持たない。
    // 描画前に所属を確定し、後からプロジェクトの保持状態が変わっても操作中の値を更新しない。
    internal sealed class ProjectColorOperationSnapshot
    {
        // 一つの確定版で、同じシーンの入力配置と公開色記述を再利用する。
        internal sealed class AcceptedColors
        {
            internal readonly ProjectColorSettings Common;
            private readonly Prepared common;
            private readonly Dictionary<Guid, Lazy<Prepared>> scenes;

            internal AcceptedColors(ProjectColorSettings settings, ProjectColorDefinitionSnapshot definitions, ProjectOwnerHandle? project)
            {
                Common = ProjectColorSettingsNormalizer.Clone(settings);
                common = new(Common, definitions, project);
                scenes = Common.Scenes.Keys.ToDictionary(id => id,
                    id => new Lazy<Prepared>(() => new(Common.ForScene(id), definitions, project)));
            }

            internal Prepared ForTimeline(Guid? id) => id.HasValue && scenes.TryGetValue(id.Value, out var scene) ? scene.Value : common;
        }
        internal sealed class Prepared(ProjectColorSettings settings, ProjectColorDefinitionSnapshot definitions, ProjectOwnerHandle? project)
        {
            internal readonly ProjectColorSettings Settings = settings;
            internal readonly InputPlacementPlan InputPlacement = InputPlacementPlan.FromProject(settings);
            internal readonly Lazy<ManagedEffectProjectColorContext>? EffectColor = project is null ? null
                : new(() => EffectProcessingProjection.CaptureProjectOutput(settings, definitions, project.Project));
        }

        private readonly AcceptedColors accepted;
        private readonly Prepared prepared;
        private ProjectColorSettings settings => prepared.Settings;
        private readonly HashSet<HostObjectId> aliases;
        internal ProjectColorOperationSnapshot(ProjectColorPolicyStore origin, HostObjectId root, ProjectColorSettings settings,
            ProjectColorDefinitionOwner owner, IEnumerable<HostObjectId> aliases)
            : this(origin, root, new(settings, owner.Snapshot, null), owner, new(aliases), null, null)
        {
        }
        internal ProjectColorOperationSnapshot(ProjectColorPolicyStore origin, HostObjectId root, AcceptedColors accepted,
            ProjectColorDefinitionOwner owner, HashSet<HostObjectId> aliases, ProjectOwnerHandle? projectOwner, Guid? timelineId)
        {
            Origin = origin ?? throw new ArgumentNullException(nameof(origin));
            if (!root.IsValid)
            {
                throw new ArgumentException("Invalid operation root.", nameof(root));
            }

            if (projectOwner is not null && (!ReferenceEquals(projectOwner.Store, origin) || projectOwner.Project.HostGeneration != root.HostGeneration))
            {
                throw new ArgumentException("Foreign operation Project owner.");
            }

            if (aliases.Any(alias => !alias.IsValid || alias.HostGeneration != root.HostGeneration))
            {
                throw new ArgumentException("Invalid or foreign operation alias.", nameof(aliases));
            }

            if (!aliases.Contains(root))
            {
                throw new InvalidOperationException("Export root is absent from its frozen aliases.");
            }
            Root = root;
            Owner = owner;
            Definitions = owner.Snapshot;
            ProjectOwner = projectOwner;
            this.aliases = aliases;
            this.accepted = accepted;
            prepared = accepted.ForTimeline(timelineId);
        }
        private ProjectColorOperationSnapshot(ProjectColorOperationSnapshot parent, Prepared scene)
        {
            Root = parent.Root;
            Origin = parent.Origin;
            Owner = parent.Owner;
            Definitions = parent.Definitions;
            ProjectOwner = parent.ProjectOwner;
            aliases = parent.aliases;
            accepted = parent.accepted;
            prepared = scene;
        }
        internal ProjectColorOperationSnapshot ForTimeline(Guid timelineId)
        {
            var scene = accepted.ForTimeline(timelineId);
            return ReferenceEquals(scene, prepared) ? this : new(this, scene);
        }

        internal ColorEncodingPlan ResolveTimelineColorSpace() => settings.ResolveTimelineColorSpace(Definitions).Resolve(Definitions);
        internal (PixelEncoding Pixels, RgbColorSemantics Semantics) DescribeWorking()
        {
            var timelineColorSpace = settings.ResolveTimelineColorSpace(Definitions);
            return RgbFrameDescriptionResolver.Create(Definitions.View, ColorEncoding.FromProgram(ResolveTimelineColorSpace()),
                timelineColorSpace.ReferenceKind == "scene-referred" ? EffectReferenceKind.SceneReferred : EffectReferenceKind.DisplayReferred,
                RgbLuminanceState.Absolute, timelineColorSpace.ReferenceWhiteNits, timelineColorSpace.NominalPeakNits, requireInverse: true);
        }
        internal RgbFrameRequest PrepareRgbFrameRequest(RgbFrameRequest request)
        {
            ArgumentNullException.ThrowIfNull(request);
            if (request.Frame.Root.HostGeneration != Root.HostGeneration || request.ProjectGeneration != settings.Timeline.Generation)
            {
                throw new InvalidOperationException("rgb-operation-generation-mismatch");
            }

            if (!RgbFrameDescriptionResolver.Matches(Definitions.View, request.Encoding, request.Pixels, request.Semantics,
                requireInverse: request.Stage is FrameStage.WorkingRgb or FrameStage.RequestedRgb))
            {
                throw new InvalidOperationException("rgb-request-definition-mismatch");
            }

            if (request.TargetMode == RgbFrameTargetMode.Working)
            {
                var expected = DescribeWorking();
                if (request.TargetGeneration != settings.Timeline.Generation || !request.Encoding.Equals(ColorEncoding.FromProgram(ResolveTimelineColorSpace())) ||
                    request.Pixels != expected.Pixels || request.Semantics != expected.Semantics)
                {
                    throw new InvalidOperationException("rgb-request-timelineColorSpace-mismatch");
                }
            }
            else if (request.TargetMode == RgbFrameTargetMode.ProjectOutput)
            {
                var output = ProjectOutputIntent.ResolveColor(settings, Definitions.View);
                if (request.TargetGeneration != settings.OutputIntentGeneration || !request.Encoding.Equals(ColorEncoding.FromProgram(output.Resolved.Plan)) ||
                    request.Pixels.ReferenceWhite != output.Semantics.ReferenceWhiteNits || request.Pixels.NominalPeak != output.Semantics.NominalPeakNits ||
                    request.Semantics.ReferenceKind != output.Semantics.ReferenceKind || request.Semantics.Luminance != RgbLuminanceState.Absolute)
                {
                    throw new InvalidOperationException("rgb-request-output-mismatch");
                }
            }
            return request;
        }
        internal bool TryAcceptRgbFrameResult(RgbFrameCapabilities? capabilities, RgbFrameRequest request, ColorFrameInfo actual,
            string operationToken, long projectGeneration, long targetGeneration, string? appliedDeliveryPlan,
            out RgbFrameAcceptance? accepted, out string reason)
        {
            accepted = null;
            reason = "rgb-result-definition-mismatch";
            try
            {
                PrepareRgbFrameRequest(request);
                if (actual.RgbSemantics is null || !RgbFrameDescriptionResolver.Matches(Definitions.View, actual.PixelEncoding, actual.Encoding, actual.RgbSemantics,
                    requireInverse: actual.Stage is FrameStage.WorkingRgb or FrameStage.RequestedRgb))
                {
                    return false;
                }
            }
            catch (Exception error) when (error is ArgumentException or System.IO.InvalidDataException or InvalidOperationException or NotSupportedException)
            {
                reason = "rgb-result-rejected:" + error.Message;
                return false;
            }
            return RgbFrameAcceptance.TryCreate(capabilities, request, actual, operationToken, projectGeneration, targetGeneration, appliedDeliveryPlan, out accepted, out reason);
        }
        internal HostObjectId Root
        {
            get;
        }
        internal ProjectOwnerHandle? ProjectOwner
        {
            get;
        }
        internal ProjectColorPolicyStore Origin
        {
            get;
        }
        internal ProjectColorDefinitionOwner Owner
        {
            get;
        }
        internal ProjectColorDefinitionSnapshot Definitions
        {
            get;
        }
        internal InputPlacementPlan InputPlacement => prepared.InputPlacement;
        internal void RequireExportSettings()
        {
            if (settings.SettingsReadError is not null)
            {
                throw new InvalidOperationException("Project color settings must be applied before writing: " + settings.SettingsReadError);
            }
        }

        internal ProjectColorSettings CaptureSettings()
        {
            var copy = CaptureRenderSettings();
            copy.Scenes = ProjectColorSettingsNormalizer.CloneScenes(accepted.Common);
            return copy;
        }
        internal ProjectColorSettings CaptureRenderSettings() => ProjectColorSettingsNormalizer.Clone(settings, includeScenes: false);
        internal ManagedEffectProjectColorContext GetEffectColor(ProjectOwnerHandle project)
        {
            if (!ReferenceEquals(project.Store, Origin) || (ProjectOwner is not null && !ReferenceEquals(ProjectOwner, project)))
            {
                throw new InvalidOperationException("project-effect-color-owner-mismatch");
            }

            return prepared.EffectColor?.Value ?? EffectProcessingProjection.CaptureProjectOutput(settings, Definitions, project.Project);
        }
        internal bool Contains(object? identity) => identity is HostObjectId info && aliases.Contains(info);
    }

}
