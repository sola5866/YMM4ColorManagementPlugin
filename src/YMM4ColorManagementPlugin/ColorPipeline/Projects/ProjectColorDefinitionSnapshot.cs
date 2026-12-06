using YMM4ColorManagementPlugin.PluginApi.Color;
using System.IO;
using YMM4ColorManagementPlugin.ColorModel.Catalog;
using YMM4ColorManagementPlugin.ColorModel.Definitions;
using YMM4ColorManagementPlugin.PluginApi;
namespace YMM4ColorManagementPlugin.ColorPipeline.Projects
{
    // 不変のスナップショットを別のプロジェクトが借りる場合も、所属は各プロジェクトの所有者が管理する。
    // 登録表や GPU 状態は定義のスナップショットに含めない。
    internal sealed class ProjectColorDefinitionOwner(ProjectColorDefinitionSnapshot snapshot)
    {
        internal ProjectColorDefinitionSnapshot Snapshot { get; } = snapshot ?? throw new ArgumentNullException(nameof(snapshot));
    }

    // 実行用の定義をプロジェクト内に保持する。カタログはプロジェクトを開くときにインストール済みのプリセットから解決する。
    // 参照先は操作中に固定する。再読み込みやネイティブ資源・GPU の管理は別の責務。
    internal sealed class ProjectColorDefinitionSnapshot
    {
        internal ProjectColorDefinitionSnapshot(ColorDefinitionCatalog catalog, ColorDefinitionCatalog project, ColorDefinitionCatalog? item = null)
        {
            ArgumentNullException.ThrowIfNull(catalog);
            ArgumentNullException.ThrowIfNull(project);
            if (catalog.Scope != DefinitionScope.Catalog || project.Scope != DefinitionScope.Project)
            {
                throw new InvalidDataException("project-color-definition-scope");
            }

            if (item is not null && item.Scope != DefinitionScope.Item)
            {
                throw new InvalidDataException("effect-item-definition-scope");
            }

            var view = item is null ? new ColorDefinitionView(catalog, project) : new ColorDefinitionView(catalog, project, item);
            foreach (var document in catalog.Documents.Values)
            {
                _ = view.ResolveDependencies(document.Reference(catalog.Scope));
            }

            foreach (var document in project.Documents.Values)
            {
                _ = view.ResolveDependencies(document.Reference(project.Scope));
            }

            if (item is not null)
            {
                foreach (var document in item.Documents.Values)
                {
                    _ = view.ResolveDependencies(document.Reference(DefinitionScope.Item));
                }
            }

            Catalog = catalog;
            Project = project;
            View = view;
        }
        internal ColorDefinitionCatalog Catalog
        {
            get;
        }
        internal ColorDefinitionCatalog Project
        {
            get;
        }
        internal ColorDefinitionView View
        {
            get;
        }
        internal ProjectColorDefinitionSnapshot WithItemSources(IReadOnlyList<DefinitionSource> sources)
        {
            if (sources.Count == 0)
            {
                return this;
            }

            return new(Catalog, Project, new(DefinitionScope.Item, sources.Select(source =>
            {
                var document = ColorDefinitionDocument.Read(source.Json);
                if (document.Reference(DefinitionScope.Item) != source.Reference)
                {
                    throw new InvalidDataException("effect-item-definition-digest");
                }

                return document;
            })));
        }
    }

}
