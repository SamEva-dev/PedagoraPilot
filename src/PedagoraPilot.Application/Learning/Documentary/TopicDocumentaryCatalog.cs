using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using PedagoraPilot.Contracts.Learning;
using PedagoraPilot.Domain.Learning;

namespace PedagoraPilot.Application.Learning.Documentary;

/// <summary>Immutable, read-only pedagogical reference metadata, independent of learner records.
/// The five group definitions are canonical. Profiles can be replaced by an operator without changing clients.</summary>
public sealed class TopicDocumentaryCatalog
{
    private static readonly IReadOnlyList<DocumentaryGroupDto> CanonicalGroups = Array.AsReadOnly(new DocumentaryGroupDto[]
    {
        new("FULL_REGULATORY", "documentary.groups.FULL_REGULATORY", "#22854B", "#FFFFFF", 90, 100, 5, 15),
        new("MOSTLY_REGULATORY", "documentary.groups.MOSTLY_REGULATORY", "#80B84B", "#182016", 70, 90, 4, 15),
        new("MIXED", "documentary.groups.MIXED", "#E3BC32", "#182016", 40, 70, 3, 20),
        new("LOW_COVERAGE", "documentary.groups.LOW_COVERAGE", "#ED8B36", "#182016", 10, 40, 2, 25),
        new("VERY_LOW_COVERAGE", "documentary.groups.VERY_LOW_COVERAGE", "#D64545", "#FFFFFF", 0, 10, 1, 25),
    });
    private readonly TopicDocumentaryProfile[] profiles;
    private TopicDocumentaryCatalog(TopicDocumentaryProfile[] profiles) => this.profiles = profiles;
    public IReadOnlyList<DocumentaryGroupDto> Groups => CanonicalGroups;

    public static TopicDocumentaryCatalog LoadDefault()
    {
        using var stream = typeof(TopicDocumentaryCatalog).Assembly.GetManifestResourceStream("PedagoraPilot.TopicDocumentaryClassification.json")
            ?? throw new InvalidOperationException("Embedded documentary classification configuration is missing.");
        using var reader = new StreamReader(stream);
        return Parse(reader.ReadToEnd());
    }

    public static TopicDocumentaryCatalog Parse(string json)
    {
        var config = JsonSerializer.Deserialize<CatalogConfig>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
        }) ?? throw Invalid("configuration is empty");
        if (config.Profiles is null) throw Invalid("profiles are required");
        var result = new List<TopicDocumentaryProfile>();
        var codes = new HashSet<string>(StringComparer.Ordinal);
        // A scope may have one general profile, plus non-overlapping version-specific overrides.
        var scopes = new HashSet<(string Family, string Certification, Guid? Version)>();
        foreach (var raw in config.Profiles)
        {
            if (raw is null) throw Invalid("null profile");
            var code = RequiredCode(raw.Code, "profile code");
            var familyCode = RequiredCode(raw.FamilyCode, "training family code");
            var prefix = RequiredCode(raw.TopicCodePrefix, "topic code prefix");
            if (!codes.Add(code)) throw Invalid($"duplicate profile {code}");
            if (raw.ExpectedThemeCount is < 1 or > 10000) throw Invalid($"invalid theme count in {code}");
            if (raw.CertificationCodes is null || raw.CertificationCodes.Length == 0) throw Invalid($"missing certification codes in {code}");
            var certifications = raw.CertificationCodes.Select(x => RequiredCode(x, "certification code")).ToArray();
            if (certifications.Distinct(StringComparer.Ordinal).Count() != certifications.Length) throw Invalid($"duplicate certification in {code}");
            var versions = raw.ReferentialVersionIds ?? [];
            if (versions.Contains(Guid.Empty) || versions.Distinct().Count() != versions.Length) throw Invalid($"invalid version override in {code}");
            var selectors = versions.Length == 0 ? new Guid?[] { null } : versions.Select(x => (Guid?)x).ToArray();
            foreach (var certification in certifications)
                foreach (var version in selectors)
                    if (!scopes.Add((familyCode, certification, version))) throw Invalid($"ambiguous scope in {code}");

            var groupMap = new Dictionary<int, DocumentaryGroupDto>();
            var assignedGroups = new HashSet<string>(StringComparer.Ordinal);
            foreach (var assignment in raw.Assignments ?? throw Invalid($"missing group assignments in {code}"))
            {
                if (assignment is null) throw Invalid($"null assignment in {code}");
                var group = CanonicalGroups.SingleOrDefault(x => x.Code == assignment.GroupCode)
                    ?? throw Invalid($"unknown group in {code}");
                if (!assignedGroups.Add(group.Code)) throw Invalid($"duplicate group in {code}");
                foreach (var number in assignment.ThemeNumbers ?? throw Invalid($"missing theme numbers in {code}"))
                    if (number < 1 || number > raw.ExpectedThemeCount || !groupMap.TryAdd(number, group))
                        throw Invalid($"invalid or duplicate theme {number} in {code}");
            }
            // Exactly five group definitions, including empty groups where appropriate for other trainings.
            if (assignedGroups.Count != CanonicalGroups.Count || groupMap.Count != raw.ExpectedThemeCount)
                throw Invalid($"incomplete group classification in {code}");

            var families = new Dictionary<int, DocumentaryFamilyDto>();
            var familyCodes = new HashSet<string>(StringComparer.Ordinal);
            var orders = new HashSet<int>();
            foreach (var family in raw.Families ?? throw Invalid($"missing thematic families in {code}"))
            {
                if (family is null) throw Invalid($"null thematic family in {code}");
                var entry = new DocumentaryFamilyDto(RequiredCode(family.Code, "thematic family code"),
                    RequiredLabel(family.LabelFr), RequiredLabel(family.LabelEn), family.SortOrder);
                if (entry.SortOrder < 1 || !orders.Add(entry.SortOrder) || !familyCodes.Add(entry.Code))
                    throw Invalid($"duplicate family code/order in {code}");
                var numbers = family.ThemeNumbers ?? throw Invalid($"missing family theme numbers in {code}");
                if (numbers.Length == 0) throw Invalid($"empty thematic family in {code}");
                foreach (var number in numbers)
                    if (!groupMap.ContainsKey(number) || !families.TryAdd(number, entry))
                        throw Invalid($"invalid or duplicate family membership for theme {number} in {code}");
            }
            if (families.Count != groupMap.Count) throw Invalid($"incomplete family classification in {code}");
            var metadata = groupMap.ToDictionary(x => x.Key, x => new TopicDocumentaryClassificationDto(
                code, raw.ExpectedThemeCount, x.Value, families[x.Key]));
            result.Add(new TopicDocumentaryProfile(familyCode, certifications, versions, prefix,
                new ReadOnlyDictionary<int, TopicDocumentaryClassificationDto>(metadata)));
        }
        return new TopicDocumentaryCatalog(result.ToArray());
    }

    public TopicDocumentaryProfile? FindProfile(string familyCode, string? certificationCode, Guid versionId)
    {
        var matching = profiles.Where(p => p.Matches(familyCode, certificationCode)).ToArray();
        return matching.SingleOrDefault(p => p.IsVersionOverride(versionId)) ?? matching.SingleOrDefault(p => p.IsGeneral);
    }

    private static string RequiredCode(string? value, string name)
    {
        var code = value?.Trim();
        if (string.IsNullOrEmpty(code) || code.Length > 80 || !Regex.IsMatch(code, "^[A-Z0-9_-]+$")) throw Invalid($"invalid {name}");
        return code;
    }
    private static string RequiredLabel(string? value) => string.IsNullOrWhiteSpace(value) || value.Trim().Length > 120
        ? throw Invalid("invalid translated family label") : value.Trim();
    private static InvalidOperationException Invalid(string reason) => new($"Invalid documentary classification: {reason}.");

    private sealed class CatalogConfig { public CatalogConfig() { } public ProfileConfig?[]? Profiles { get; set; } }
    private sealed class ProfileConfig
    {
        public ProfileConfig() { }
        public string? Code { get; set; }
        public string? FamilyCode { get; set; }
        public string[]? CertificationCodes { get; set; }
        public Guid[]? ReferentialVersionIds { get; set; }
        public int ExpectedThemeCount { get; set; }
        public string? TopicCodePrefix { get; set; }
        public GroupAssignment?[]? Assignments { get; set; }
        public FamilyAssignment?[]? Families { get; set; }
    }
    private sealed class GroupAssignment { public GroupAssignment() { } public string? GroupCode { get; set; } public int[]? ThemeNumbers { get; set; } }
    private sealed class FamilyAssignment
    {
        public FamilyAssignment() { }
        public string? Code { get; set; }
        public string? LabelFr { get; set; }
        public string? LabelEn { get; set; }
        public int SortOrder { get; set; }
        public int[]? ThemeNumbers { get; set; }
    }
}

public sealed class TopicDocumentaryProfile
{
    private readonly string family;
    private readonly string[] certifications;
    private readonly Guid[] versionIds;
    private readonly string prefix;
    private readonly IReadOnlyDictionary<int, TopicDocumentaryClassificationDto> topics;
    internal TopicDocumentaryProfile(string family, string[] certifications, Guid[] versionIds, string prefix,
        IReadOnlyDictionary<int, TopicDocumentaryClassificationDto> topics)
    {
        this.family = family; this.certifications = certifications; this.versionIds = versionIds;
        this.prefix = prefix; this.topics = topics;
    }
    internal bool IsGeneral => versionIds.Length == 0;
    internal bool IsVersionOverride(Guid versionId) => versionIds.Contains(versionId);
    internal bool Matches(string familyCode, string? certificationCode) =>
        string.Equals(family, familyCode?.Trim(), StringComparison.OrdinalIgnoreCase) &&
        certifications.Contains(certificationCode?.Trim() ?? "", StringComparer.OrdinalIgnoreCase);

    // Both existing stable code and number must agree; don't classify a renumbered/custom extra topic by number alone.
    public TopicDocumentaryClassificationDto? Classify(string topicCode, int? number) =>
        number is int n && topics.TryGetValue(n, out var metadata) &&
        string.Equals(topicCode, prefix + n.ToString("D3", CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase)
            ? metadata : null;
}

public sealed record TopicDocumentaryScope(Guid ReferentialVersionId, TopicDocumentaryProfile Profile)
{
    public TopicDocumentaryClassificationDto? Classify(PedagogicalTopic topic) =>
        topic.ReferentialVersionId == ReferentialVersionId ? Profile.Classify(topic.Code, topic.Number) : null;
}
