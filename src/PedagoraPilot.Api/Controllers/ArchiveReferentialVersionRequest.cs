namespace PedagoraPilot.Api.Controllers;

public sealed record ArchiveReferentialVersionRequest(string ExpectedVersionLabel, string Reason, DateOnly EffectiveTo);
