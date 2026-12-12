using PedagoraPilot.Application.Common.Errors;
using PedagoraPilot.Contracts.Reporting;

namespace PedagoraPilot.Application.Abstractions.Audit;

public static class AuditQueryPolicy
{
    public static AuditFilterDto Normalize(AuditFilterDto? filter)
    {
        filter ??= new();
        var search = Clean(filter.Search, 120);
        var entityId = Clean(filter.EntityId, 120);
        var category = Clean(filter.Category, 40)?.ToLowerInvariant();
        if (category is not null && !AuditBusinessEvent.IsKnownCategory(category))
            throw new ValidationApplicationException(ErrorKeys.ValidationFailed);
        return new(search, category, entityId, filter.ChangesOnly) { ExportSnapshot = filter.ExportSnapshot };
    }

    private static string? Clean(string? value, int max)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        value = value.Trim();
        if (value.Length > max || value.Contains('\0'))
            throw new ValidationApplicationException(ErrorKeys.ValidationFailed);
        return value;
    }

    // PostgreSQL ILIKE uses ! as the explicit escape character.
    public static string LiteralPattern(string value) => "%" + value.Replace("!", "!!")
        .Replace("%", "!%").Replace("_", "!_") + "%";
}
