using System;
using System.Collections.Generic;
using System.Linq;
using ControlTower.Core.Models;

namespace ControlTower.Core.Composition
{
    public static class ProjectViewPolicy
    {
        public static IEnumerable<ProjectOverview> Apply(IEnumerable<ProjectOverview> projects,
            string searchText, RepoState? state, bool attentionOnly, string sortMode)
        {
            if (!string.IsNullOrWhiteSpace(searchText))
            {
                var search = searchText.Trim().ToLowerInvariant();
                projects = projects.Where(project => Matches(project, search));
            }
            if (state.HasValue)
                projects = projects.Where(project => project.RepoState == state.Value);
            if (attentionOnly)
                projects = projects.Where(project => project.Risk is not (ProjectRisk.Healthy or ProjectRisk.Unpublished));

            var grouped = projects
                .OrderBy(project => string.Equals(project.Group, "Ungrouped", StringComparison.OrdinalIgnoreCase))
                .ThenBy(project => project.Group ?? string.Empty);
            var ranked = sortMode switch
            {
                ProjectSortModes.Name => grouped,
                ProjectSortModes.RecentActivity => grouped.ThenBy(p => p.Activity).ThenBy(p => p.Risk),
                _ => grouped.ThenBy(p => p.Risk).ThenBy(p => p.Activity),
            };
            return ranked.ThenBy(project => project.DisplayName);
        }

        private static bool Matches(ProjectOverview project, string search)
        {
            bool Contains(string value) => value?.ToLowerInvariant().Contains(search) == true;
            return Contains(project.DisplayName) || Contains(project.RepoLocation) ||
                Contains(project.LocalPath) || Contains(project.Branch) || Contains(project.Summary) ||
                Contains(project.WorkspaceMode) || Contains(project.RiskSummary);
        }
    }
}
