using ControlTower.Infrastructure.Yaml;

namespace ControlTower.Tests;

#pragma warning disable CS0618 // PlanningBoard types are V0-only per ADR-001; tests exercise the parser.

public class PlanningBoardYamlProviderTests
{
    [Theory]
    [InlineData("Now", "Mission", "Now")]
    [InlineData(">", "Mission", "Mission")]
    [InlineData("", ">", "Current focus: Deliver")]
    public void Summary_PrefersFocusThenMissionThenActiveWave(string focus, string mission, string expected)
    {
        var result = new PlanningBoardYamlProvider().ParseFromContent($$"""
            roadmap:
              product: {name: Demo, primary_mission: '{{mission}}'}
              current_state: {current_focus: '{{focus}}'}
              waves:
                - ignored
                - name: Deliver
                  status: in_progress
                  objective: '>'
                  features:
                    - []
                    - name: Import
                      priority: high
                      work_items: [null, {id: w1, title: Read files, area: disk}]
            """, "roadmap.yaml");
        Assert.Empty(result.Issues);
        Assert.Equal(expected, result.Summary.Summary);
        var wave = Assert.Single(result.Summary.Nodes);
        Assert.Empty(wave.Subtitle);
        var feature = Assert.Single(wave.Children);
        Assert.Equal("high", feature.Subtitle);
        var item = Assert.Single(feature.Children);
        Assert.Equal("Read files", item.Title);
        Assert.Equal("disk", item.Subtitle);
    }

    [Fact]
    public void NonScalarFieldsAndMissingSequences_KeepAnEmptyBoardWithSource()
    {
        var result = new PlanningBoardYamlProvider().ParseFromContent(
            "roadmap: {product: {name: [ignored]}, waves: invalid}", "source");
        Assert.Equal("source", result.Summary.Source);
        Assert.Equal("Planning board", result.Summary.Title);
        Assert.Equal("0 waves available", result.Summary.Summary);
        Assert.Empty(result.Summary.Nodes);
    }

    [Fact]
    public void ParseFromContent_MalformedYaml_AddsValidationIssue()
    {
        var provider = new PlanningBoardYamlProvider();
        // YAML with an unterminated quote — pure malformed.
        var bad = "roadmap:\n  product:\n    name: \"unterminated\n";

        var result = provider.ParseFromContent(bad, "test/roadmap.yaml");

        Assert.NotEmpty(result.Issues);
        Assert.Contains(result.Issues, i => i.Code == "planning/yaml/malformed");
    }

    [Fact]
    public void ParseFromContent_WellFormedYaml_NoIssues()
    {
        var provider = new PlanningBoardYamlProvider();
        var ok = @"roadmap:
  product:
    name: Demo
";
        var result = provider.ParseFromContent(ok, "test/roadmap.yaml");
        Assert.Empty(result.Issues);
    }
}

#pragma warning restore CS0618
