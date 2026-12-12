using PedagoraPilot.Application.Abstractions.Audit;
using PedagoraPilot.Application.Common.Errors;
using PedagoraPilot.Contracts.Reporting;
using Xunit;

namespace PedagoraPilot.Application.UnitTests;
public sealed class AuditQueryPolicyTests
{
    [Fact] public void Normalizes_filters() => Assert.Equal(new AuditFilterDto("Martin", "cohorts", null, true),
        AuditQueryPolicy.Normalize(new(" Martin ", " COHORTS ", " ", true)));
    [Fact] public void Rejects_unknown_category() => Assert.Throws<ValidationApplicationException>(() => AuditQueryPolicy.Normalize(new(Category: "invalid")));
    [Fact] public void Rejects_long_search() => Assert.Throws<ValidationApplicationException>(() => AuditQueryPolicy.Normalize(new(Search: new string('a', 121))));
    [Fact] public void Escapes_pattern_metacharacters() => Assert.Equal("%a!%!_!!b%", AuditQueryPolicy.LiteralPattern("a%_!b"));
    [Fact] public void Category_filters_use_same_catalog_as_display()
    {
        Assert.Contains("CreateCohortCommand", AuditBusinessEvent.ActionsForCategory("cohorts"));
        Assert.Contains("CreateCohortCommand", AuditBusinessEvent.ActionsForCategory("other"));
        Assert.DoesNotContain("UnrecognizedCommand", AuditBusinessEvent.ActionsForCategory("other"));
    }
}
