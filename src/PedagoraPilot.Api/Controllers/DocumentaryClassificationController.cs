using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using PedagoraPilot.Application.Learning.Documentary;
using PedagoraPilot.Contracts.Learning;

namespace PedagoraPilot.Api.Controllers;

// Only the five universal, non-tenant-specific pedagogical group definitions are exposed here.
// Actual topic assignments are returned by the existing authorized topic/catalog/progress endpoints.
[ApiController, Authorize, Route("api/v1/learning/documentary-classification")]
public sealed class DocumentaryClassificationController(TopicDocumentaryCatalog catalog) : ControllerBase
{
    [HttpGet("groups")]
    public IReadOnlyList<DocumentaryGroupDto> GetGroups() => catalog.Groups;
}
