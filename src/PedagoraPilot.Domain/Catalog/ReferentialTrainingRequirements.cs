using PedagoraPilot.Domain.Common;
namespace PedagoraPilot.Domain.Catalog;

public sealed record TrainingVolumeRequirement(string Code, string Label, string Category, int Hours, bool Mandatory);
public sealed record TrainingPlacementRequirement(string Code, string Label, int Hours, bool Mandatory, string? Objective);
public sealed record ReferentialTrainingRequirements(TrainingVolumeRequirement[] Volumes, TrainingPlacementRequirement[] Placements)
{
    public static ReferentialTrainingRequirements Empty => new([], []);
    public static ReferentialTrainingRequirements Normalize(ReferentialTrainingRequirements? value, int totalHours)
    {
        if (value?.Volumes is null || value.Placements is null || value.Volumes.Length > 100 || value.Placements.Length > 100)
            throw new DomainException("REFERENTIAL_REQUIREMENTS_INVALID");
        static string Text(string? value, int max)
        {
            var s = value?.Trim();
            if (string.IsNullOrEmpty(s) || s.Length > max) throw new DomainException("REFERENTIAL_REQUIREMENTS_INVALID");
            return s;
        }
        static string Code(string? value)
        {
            var s = Text(value, 64).ToUpperInvariant();
            if (s.Any(c => !(c is >= 'A' and <= 'Z' or >= '0' and <= '9' or '-' or '_'))) throw new DomainException("REFERENTIAL_REQUIREMENTS_INVALID");
            return s;
        }
        static int Hours(int hours) => hours is > 0 and <= 100000 ? hours : throw new DomainException("REFERENTIAL_REQUIREMENTS_INVALID");
        if (value.Volumes.Any(x => x is null) || value.Placements.Any(x => x is null)) throw new DomainException("REFERENTIAL_REQUIREMENTS_INVALID");
        var volumes = value.Volumes.Select(x => {
            var category = Text(x.Category, 30).ToLowerInvariant();
            if (category is not ("classroom" or "driving" or "internship" or "assessment" or "other")) throw new DomainException("REFERENTIAL_REQUIREMENTS_INVALID");
            return new TrainingVolumeRequirement(Code(x.Code), Text(x.Label, 300), category, Hours(x.Hours), x.Mandatory);
        }).ToArray();
        var placements = value.Placements.Select(x => new TrainingPlacementRequirement(Code(x.Code), Text(x.Label, 300), Hours(x.Hours), x.Mandatory, string.IsNullOrWhiteSpace(x.Objective) ? null : Text(x.Objective, 2000))).ToArray();
        if (volumes.Select(x => x.Code).Distinct().Count() != volumes.Length || placements.Select(x => x.Code).Distinct().Count() != placements.Length || volumes.Sum(x => (long)x.Hours) > totalHours)
            throw new DomainException("REFERENTIAL_REQUIREMENTS_INVALID");
        return new(volumes, placements);
    }
}
