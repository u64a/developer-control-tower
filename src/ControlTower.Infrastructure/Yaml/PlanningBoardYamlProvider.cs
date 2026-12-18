using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ControlTower.Core.Contracts;
using ControlTower.Core.Models;
using ControlTower.Core.Validation;
using YamlDotNet.RepresentationModel;

namespace ControlTower.Infrastructure.Yaml
{
    public sealed class PlanningBoardYamlProvider : IPlanningBoardProvider
    {
        public PlanningBoardLoadResult LoadPlanningBoard(string projectRootPath)
        {
            // Try .github\roadmap.yaml first, then resources\roadmap.yaml
            var candidates = new[]
            {
                Path.Combine(projectRootPath, ".github", "roadmap.yaml"),
                Path.Combine(projectRootPath, "resources", "roadmap.yaml"),
            };

            foreach (var candidate in candidates)
            {
                if (File.Exists(candidate))
                {
                    var content = File.ReadAllText(candidate);
                    var label = Path.GetRelativePath(projectRootPath, candidate);
                    return ParseFromContent(content, label);
                }
            }
            return new PlanningBoardLoadResult();
        }

        public PlanningBoardLoadResult ParseFromContent(string yamlContent, string sourceLabel)
        {
            var result = new PlanningBoardLoadResult();
            if (string.IsNullOrWhiteSpace(yamlContent))
            {
                return result;
            }

            result.Summary.Source = sourceLabel ?? string.Empty;

            try
            {
                var yaml = new YamlStream();
                using (var reader = new StringReader(yamlContent))
                {
                    yaml.Load(reader);
                }

                if (yaml.Documents.Count == 0)
                {
                    return result;
                }

                var root = yaml.Documents[0].RootNode as YamlMappingNode;
                if (root == null)
                {
                    return result;
                }

                var roadmapNode = GetMapping(root, "roadmap");
                if (roadmapNode == null)
                {
                    return result;
                }

                var product = GetMapping(roadmapNode, "product");
                result.Summary.Title = GetScalar(product, "name");
                result.Summary.Summary = Prose(GetMapping(roadmapNode, "current_state"), "current_focus")
                    ?? Prose(product, "primary_mission") ?? string.Empty;
                foreach (var wave in Entries(roadmapNode, "waves"))
                    result.Summary.Nodes.Add(ReadWave(wave));
            }
            catch (Exception ex)
            {
                // M1: surface parse errors instead of returning a silent
                // empty board. Callers should treat a malformed roadmap as a
                // visible failure, not as "no plan".
                result.Issues.Add(new ValidationIssue(
                    IssueSeverity.Error,
                    "planning/yaml/malformed",
                    "roadmap.yaml contains malformed YAML: " + ex.Message));
            }

            if (string.IsNullOrWhiteSpace(result.Summary.Title))
            {
                result.Summary.Title = "Planning board";
            }

            if (string.IsNullOrWhiteSpace(result.Summary.Summary))
            {
                var activeWave = result.Summary.Nodes.FirstOrDefault(node => node.Status == "in_progress");
                result.Summary.Summary = activeWave == null
                    ? result.Summary.Nodes.Count + " waves available"
                    : "Current focus: " + activeWave.Title;
            }

            return result;
        }

        private static YamlMappingNode GetMapping(YamlMappingNode parent, string key)
        {
            YamlNode value;
            if (parent.Children.TryGetValue(new YamlScalarNode(key), out value))
            {
                return value as YamlMappingNode;
            }

            return null;
        }

        private static PlanningNodeSummary ReadWave(YamlMappingNode mapping)
        {
            var wave = ReadNode(mapping, Prose(mapping, "objective") ?? string.Empty);
            foreach (var entry in Entries(mapping, "features"))
            {
                var feature = ReadNode(entry, GetScalar(entry, "priority"));
                foreach (var item in Entries(entry, "work_items"))
                {
                    feature.Children.Add(new PlanningNodeSummary
                    {
                        Id = GetScalar(item, "id"),
                        Title = GetScalar(item, "title"),
                        Subtitle = GetScalar(item, "area")
                    });
                }
                wave.Children.Add(feature);
            }
            return wave;
        }

        private static PlanningNodeSummary ReadNode(YamlMappingNode entry, string subtitle) => new()
        {
            Id = GetScalar(entry, "id"),
            Title = GetScalar(entry, "name"),
            Status = GetScalar(entry, "status"),
            Subtitle = subtitle
        };

        private static IEnumerable<YamlMappingNode> Entries(YamlMappingNode parent, string key) =>
            parent.Children.TryGetValue(new YamlScalarNode(key), out var value) && value is YamlSequenceNode sequence
                ? sequence.Children.OfType<YamlMappingNode>()
                : Enumerable.Empty<YamlMappingNode>();

        private static string Prose(YamlMappingNode parent, string key)
        {
            var text = GetScalar(parent, key);
            return string.IsNullOrWhiteSpace(text) || text == ">" ? null : text;
        }

        private static string GetScalar(YamlMappingNode parent, string key)
        {
            if (parent == null) return string.Empty;
            YamlNode value;
            if (parent.Children.TryGetValue(new YamlScalarNode(key), out value))
            {
                var scalar = value as YamlScalarNode;
                if (scalar != null && scalar.Value != null && scalar.Value != "null")
                {
                    return scalar.Value;
                }
            }

            return string.Empty;
        }
    }
}
