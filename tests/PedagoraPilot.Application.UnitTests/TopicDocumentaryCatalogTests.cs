using System.Text.Json.Nodes;
using PedagoraPilot.Application.Learning.Documentary;
using PedagoraPilot.Application.Learning.Progress;
using PedagoraPilot.Domain.Learning;
using Xunit;

namespace PedagoraPilot.Application.UnitTests;

public sealed class TopicDocumentaryCatalogTests
{
    private static readonly IReadOnlyDictionary<string, int[]> Expected = new Dictionary<string, int[]>
    {
        ["FULL_REGULATORY"] = [2,3,4,5,12,25,30,31,32,33,34,35,36,37,38,39,40,41,42,45,46,47,48,55],
        ["MOSTLY_REGULATORY"] = [1,6,7,18,24,26,28,29,44,52,54,57],
        ["MIXED"] = [15,17,19,20,21,22,23,43,51,53],
        ["LOW_COVERAGE"] = [8,9,11,16,49,50],
        ["VERY_LOW_COVERAGE"] = [10,13,14,27,56,58],
    };

    [Theory]
    [InlineData("RNCP41862")]
    [InlineData("RNCP35329")]
    public void Actual_ECSR_catalog_is_classified_exactly_without_reseeding_or_changing_titles(string certification)
    {
        var versionId = Guid.NewGuid();
        var catalog = TopicDocumentaryCatalog.LoadDefault();
        var profile = Assert.IsType<TopicDocumentaryProfile>(catalog.FindProfile("ROAD_EDUCATION", certification, versionId));
        var scope = new TopicDocumentaryScope(versionId, profile);
        var topics = ImportTpEcsr58TopicsCommandHandler.BuildCatalog(versionId).OrderBy(x => x.Number).ToArray();
        Assert.Equal(58, topics.Length);
        var before = topics.Select(t => (t.Id, t.Code, t.Number, t.Title, t.Category, t.Version)).ToArray();
        var rows = topics.Select(t => (Topic: t, Classification: Assert.IsType<PedagoraPilot.Contracts.Learning.TopicDocumentaryClassificationDto>(scope.Classify(t)))).ToArray();
        foreach (var (group, numbers) in Expected)
            Assert.Equal(numbers, rows.Where(x => x.Classification.Group.Code == group).Select(x => x.Topic.Number!.Value).ToArray());
        Assert.Equal(58, rows.Select(x => x.Topic.Id).Distinct().Count());
        Assert.Equal(21, rows.Count(x => x.Classification.Family.Code == "HUMAN"));
        Assert.Equal(9, rows.Count(x => x.Classification.Family.Code == "VEHICLE"));
        Assert.Equal(28, rows.Count(x => x.Classification.Family.Code == "ENVIRONMENT"));
        Assert.All(rows, x => Assert.Equal(x.Topic.Number <= 21 ? "HUMAN" : x.Topic.Number <= 30 ? "VEHICLE" : "ENVIRONMENT", x.Classification.Family.Code));
        Assert.Equal(before, topics.Select(t => (t.Id, t.Code, t.Number, t.Title, t.Category, t.Version)).ToArray());
    }

    [Fact]
    public void Palette_priorities_coverage_and_revision_shares_are_exact()
    {
        var groups = TopicDocumentaryCatalog.LoadDefault().Groups;
        Assert.Equal(new[]{"#22854B", "#80B84B", "#E3BC32", "#ED8B36", "#D64545"}, groups.Select(x => x.Color));
        Assert.Equal(new[]{"#FFFFFF", "#182016", "#182016", "#182016", "#FFFFFF"}, groups.Select(x => x.TextColor));
        Assert.Equal(new[]{90,70,40,10,0}, groups.Select(x => x.MinCoverage));
        Assert.Equal(new[]{100,90,70,40,10}, groups.Select(x => x.MaxCoverage));
        Assert.Equal(new[]{5,4,3,2,1}, groups.Select(x => x.RevisionPriority));
        Assert.Equal(new[]{15,15,20,25,25}, groups.Select(x => x.RecommendedRevisionPercent));
        Assert.Equal(100, groups.Sum(x => x.RecommendedRevisionPercent));
    }

    [Fact]
    public void Unknown_training_custom_extra_renumbered_and_foreign_version_topics_are_not_assigned_ECSR_metadata()
    {
        var catalog = TopicDocumentaryCatalog.LoadDefault();
        var version = Guid.NewGuid();
        Assert.Null(catalog.FindProfile("MOTORCYCLE", "RNCP41862", version));
        Assert.Null(catalog.FindProfile("HEAVY_VEHICLE", "RNCP41862", version));
        Assert.Null(catalog.FindProfile("ROAD_EDUCATION", "UNKNOWN", version));
        Assert.Null(catalog.FindProfile("ROAD_EDUCATION", null, version));
        var scope = new TopicDocumentaryScope(version, Assert.IsType<TopicDocumentaryProfile>(catalog.FindProfile("ROAD_EDUCATION", "RNCP41862", version)));
        Assert.Null(scope.Classify(PedagogicalTopic.Create(version, "SHEET-059", 59, "Additional theme", "general", 20)));
        Assert.Null(scope.Classify(PedagogicalTopic.Create(version, "SHEET-001-OTHER", 1, "Custom code", "general", 20)));
        Assert.Null(scope.Classify(PedagogicalTopic.Create(version, "SHEET-002", 3, "Renumbered", "general", 20)));
        Assert.Null(scope.Classify(PedagogicalTopic.Create(Guid.NewGuid(), "SHEET-002", 2, "Foreign version", "general", 20)));
    }

    [Theory]
    [InlineData("duplicate-theme")]
    [InlineData("missing-theme")]
    [InlineData("unknown-group")]
    [InlineData("missing-group")]
    [InlineData("duplicate-family-member")]
    [InlineData("missing-family-member")]
    [InlineData("ambiguous-profile")]
    public void Invalid_configuration_is_rejected_at_startup(string defect)
    {
        var root = DefaultConfig();
        var profiles = root["profiles"]!.AsArray();
        var profile = profiles[0]!.AsObject();
        var assignments = profile["assignments"]!.AsArray();
        var families = profile["families"]!.AsArray();
        switch (defect)
        {
            case "duplicate-theme": assignments[0]!["themeNumbers"]!.AsArray().Add(2); break;
            case "missing-theme": assignments[0]!["themeNumbers"]!.AsArray().RemoveAt(0); break;
            case "unknown-group": assignments[0]!["groupCode"] = "INVALID"; break;
            case "missing-group": assignments.RemoveAt(0); break;
            case "duplicate-family-member": families[1]!["themeNumbers"]!.AsArray().Add(1); break;
            case "missing-family-member": families[0]!["themeNumbers"]!.AsArray().RemoveAt(0); break;
            case "ambiguous-profile": var copy = profile.DeepClone(); copy["code"] = "ANOTHER"; profiles.Add(copy); break;
        }
        Assert.Throws<InvalidOperationException>(() => TopicDocumentaryCatalog.Parse(root.ToJsonString()));
    }

    [Fact]
    public void Version_specific_profile_can_change_assignments_without_frontend_or_database_changes()
    {
        var root = DefaultConfig();
        var profiles = root["profiles"]!.AsArray();
        var version = Guid.NewGuid();
        var updated = profiles[0]!.DeepClone();
        updated["code"] = "TP_ECSR_REVIEWED";
        updated["referentialVersionIds"] = new JsonArray(JsonValue.Create(version));
        var groups = updated["assignments"]!.AsArray();
        // Test a reviewed mapping without modifying the delivered default profile.
        groups[0]!["themeNumbers"]!.AsArray()[0] = 1;
        groups[1]!["themeNumbers"]!.AsArray()[0] = 2;
        profiles.Add(updated);
        var catalog = TopicDocumentaryCatalog.Parse(root.ToJsonString());
        Assert.Equal("FULL_REGULATORY", catalog.FindProfile("ROAD_EDUCATION", "RNCP41862", version)!.Classify("SHEET-001", 1)!.Group.Code);
        Assert.Equal("MOSTLY_REGULATORY", catalog.FindProfile("ROAD_EDUCATION", "RNCP41862", Guid.NewGuid())!.Classify("SHEET-001", 1)!.Group.Code);
    }

    [Theory]
    [InlineData("MOTORCYCLE", "RNCP41862BC03")]
    [InlineData("HEAVY_VEHICLE", "RNCP41862BC04")]
    public void New_training_profiles_use_the_same_engine_without_ECSR_fallback(string family, string certification)
    {
        // Synthetic one-topic test fixture only, not a shipped classification for these trainings.
        var root = DefaultConfig();
        var profiles = root["profiles"]!.AsArray();
        var other = profiles[0]!.DeepClone();
        other["code"] = "TEST_PROFILE";
        other["familyCode"] = family;
        other["certificationCodes"] = new JsonArray(JsonValue.Create(certification));
        other["expectedThemeCount"] = 1;
        var groups = other["assignments"]!.AsArray();
        for (var i = 0; i < groups.Count; i++) groups[i]!["themeNumbers"] = i == 2 ? new JsonArray(JsonValue.Create(1)) : new JsonArray();
        var firstFamily = other["families"]!.AsArray()[0]!.DeepClone();
        firstFamily["themeNumbers"] = new JsonArray(JsonValue.Create(1));
        other["families"] = new JsonArray(firstFamily);
        profiles.Add(other);
        var catalog = TopicDocumentaryCatalog.Parse(root.ToJsonString());
        var result = catalog.FindProfile(family, certification, Guid.NewGuid())!.Classify("SHEET-001", 1);
        Assert.Equal("TEST_PROFILE", result!.ProfileCode);
        Assert.Equal("MIXED", result.Group.Code);
        Assert.Null(catalog.FindProfile(family, "RNCP41862", Guid.NewGuid()));
        Assert.Equal(5, catalog.Groups.Count);
    }

    private static JsonNode DefaultConfig()
    {
        using var stream = typeof(TopicDocumentaryCatalog).Assembly.GetManifestResourceStream("PedagoraPilot.TopicDocumentaryClassification.json")!;
        return JsonNode.Parse(stream)!;
    }
}
