using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using ControlTower.Core.Contracts;
using ControlTower.Core.Models;

namespace ControlTower.Desktop.ViewModels
{
    public sealed class ProjectEditorViewModel
    {
        private readonly IProjectCreationService _service;
        private readonly string _projectId;

        public ProjectEditorViewModel(IProjectCreationService service, IReadOnlyList<RepoStore> stores,
            ProjectCreationRequest existing, string sshTargetHint)
        {
            _service = service;
            _projectId = existing?.ProjectId ?? string.Empty;
            Stores = stores ?? Array.Empty<RepoStore>();
            if (!string.IsNullOrWhiteSpace(existing?.StoreId))
            {
                for (var i = 0; i < Stores.Count; i++)
                {
                    if (string.Equals(Stores[i].Id, existing.StoreId, StringComparison.OrdinalIgnoreCase))
                    {
                        InitialStoreIndex = i;
                        return;
                    }
                }
                MissingStoreId = existing.StoreId;
            }
            else if (existing != null && !string.IsNullOrWhiteSpace(sshTargetHint))
            {
                // Never fall back to the default local store for an unmatched SSH edit.
                HasUnresolvedSsh = true;
            }
            else if (Stores.Count > 0)
            {
                InitialStoreIndex = 0;
            }
        }

        public IReadOnlyList<RepoStore> Stores { get; }
        public int InitialStoreIndex { get; } = -1;
        public bool HasUnresolvedSsh { get; }
        public string MissingStoreId { get; }
        public bool IsSaving { get; private set; }

        internal static (ProjectCreationRequest Request, string SshHint) ForEdit(ProjectOverview project)
        {
            var request = new ProjectCreationRequest
            {
                ProjectId = project.Id,
                DisplayName = project.DisplayName,
                Summary = project.Summary,
                LifecycleState = string.IsNullOrWhiteSpace(project.LifecycleState) ? "active" : project.LifecycleState,
                StoreId = project.StoreId ?? string.Empty,
                Folder = project.Folder ?? string.Empty,
                GitHubUrl = project.GitHubUrl ?? string.Empty,
                AdoUrl = project.AdoUrl ?? string.Empty,
                Group = string.Equals(project.Group, "Ungrouped", StringComparison.OrdinalIgnoreCase)
                    ? string.Empty : project.Group ?? string.Empty
            };
            var unmatched = string.IsNullOrWhiteSpace(request.StoreId) &&
                !string.Equals(project.SshTarget, "Not configured", StringComparison.OrdinalIgnoreCase);
            return (request, unmatched ? project.SshTarget : null);
        }

        internal string PreviewFolder(string folder, string displayName) =>
            string.IsNullOrWhiteSpace(folder) ? ProjectIdentity.Resolve(_projectId, displayName) : folder.Trim();

        public async Task<ProjectCreationResult> SaveAsync(ProjectCreationRequest request)
        {
            if (IsSaving) return ProjectCreationResult.Fail("Save already in progress.");
            if (HasUnresolvedSsh || MissingStoreId != null || InitialStoreIndex < 0)
                return ProjectCreationResult.Fail("No matching store configured.");

            IsSaving = true;
            try
            {
                request.ProjectId = _projectId;
                request.DisplayName = request.DisplayName.Trim();
                request.Summary = request.Summary.Trim();
                if (string.IsNullOrWhiteSpace(request.LifecycleState)) request.LifecycleState = "active";
                request.Folder = request.Folder.Trim();
                request.GitHubUrl = request.GitHubUrl.Trim();
                request.AdoUrl = request.AdoUrl.Trim();
                request.Group = request.Group.Trim();
                request.AdoptExisting = true;
                return await Task.Run(() => _service.CreateProject(request));
            }
            catch (Exception ex)
            {
                return ProjectCreationResult.Fail("Could not save project: " + ex.Message);
            }
            finally
            {
                IsSaving = false;
            }
        }
    }
}
