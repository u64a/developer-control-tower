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

        public ProjectEditorViewModel(IProjectCreationService service, IReadOnlyList<RepoStore> stores,
            ProjectCreationRequest existing, string sshTargetHint)
        {
            _service = service;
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

        public async Task<ProjectCreationResult> SaveAsync(ProjectCreationRequest request)
        {
            if (IsSaving) return ProjectCreationResult.Fail("Save already in progress.");
            if (HasUnresolvedSsh || MissingStoreId != null || InitialStoreIndex < 0)
                return ProjectCreationResult.Fail("No matching store configured.");

            IsSaving = true;
            try
            {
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
