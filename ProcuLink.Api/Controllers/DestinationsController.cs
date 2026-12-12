using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using ProcuLink.Api.Auth;
using ProcuLink.Api.Services.Documents;
using ProcuLink.Core.Entities;
using ProcuLink.Core.Services;
using ProcuLink.Infrastructure;

namespace ProcuLink.Api.Controllers;

[Authorize]
[ApiController]
[Route("api/destinations")]
public sealed class DestinationsController(
    ProcuLinkDbContext db, ICurrentTenantService tenant, DocumentEngineGate gate, FlowDestinationService destinations, IBillingService billing) : ControllerBase
{
    private IActionResult? Refuse() =>
        gate.IsEnabled(tenant.OrganisationId) ? null : StatusCode(403, new { error = "document_engine_not_enabled" });

    private static IActionResult NotFoundBody() => new NotFoundObjectResult(new { error = "destination_not_found" });

    /// <summary>A create answers with no uses and no last send (it has none), so every answer has one shape.</summary>
    private static object ToDto(FlowDestination d, IEnumerable<DestinationUse>? usedBy = null, (DestinationLastSend? Sent, DestinationLastSend? Tested) last = default) =>
        new
        {
            id = d.Id, name = d.Name, protocol = d.Protocol,
            config = JsonDocument.Parse(d.ConfigJson).RootElement.Clone(),
            hasCredentials = !string.IsNullOrEmpty(d.EncryptedCredentials), createdAt = d.CreatedAt,
            usedBy = usedBy ?? [], lastSend = last.Sent, lastTest = last.Tested,
        };

    [HttpGet]
    public async Task<IActionResult> List(CancellationToken ct)
    {
        if (Refuse() is { } refused) return refused;
        var orgId = tenant.OrganisationId;
        var rows = await db.Set<FlowDestination>().Where(d => d.OrgId == orgId).OrderBy(d => d.Name).ToListAsync(ct);
        var uses = await destinations.UsesAsync(orgId, ct);
        var last = await destinations.LastSendsAsync(orgId, ct);
        return Ok(rows.Select(d => ToDto(d, uses[d.Id], last.GetValueOrDefault(d.Id))));
    }

    [HttpPost]
    [RequireOrgAdmin]
    public async Task<IActionResult> Create([FromBody] DestinationRequest request, CancellationToken ct)
    {
        if (Refuse() is { } refused) return refused;
        try
        {
            var saved = await destinations.SaveAsync(tenant.OrganisationId, null, request, ct, tenant.ClerkUserId);
            return Created($"/api/destinations/{saved.Id}", ToDto(saved));
        }
        catch (DestinationException ex)
        {
            return Rejected(ex);
        }
    }

    [HttpPut("{id:guid}")]
    [RequireOrgAdmin]
    public async Task<IActionResult> Update(Guid id, [FromBody] DestinationRequest request, CancellationToken ct)
    {
        if (Refuse() is { } refused) return refused;
        try
        {
            var saved = await destinations.SaveAsync(tenant.OrganisationId, id, request, ct, tenant.ClerkUserId);
            var uses = await destinations.UsesAsync(tenant.OrganisationId, ct);
            var last = await destinations.LastSendsAsync(tenant.OrganisationId, ct);
            return Ok(ToDto(saved, uses[saved.Id], last.GetValueOrDefault(saved.Id)));
        }
        catch (DestinationException ex)
        {
            return Rejected(ex);
        }
        catch (KeyNotFoundException)
        {
            return NotFoundBody();
        }
    }

    private IActionResult Rejected(DestinationException ex) =>
        UnprocessableEntity(new { error = ex.Code, detail = ex.Code == "unsupported_destination" ? null : ex.Message });

    [HttpDelete("{id:guid}")]
    [RequireOrgAdmin]
    public async Task<IActionResult> Delete(Guid id, CancellationToken ct)
    {
        if (Refuse() is { } refused) return refused;
        return await destinations.DeleteAsync(tenant.OrganisationId, id, ct) switch
        {
            null => NotFoundBody(),
            false => Conflict(new { error = "destination_in_use" }),
            true => NoContent(),
        };
    }

    /// <summary>A real send at our cost: refused while the workspace cannot send documents, and rate-limited per workspace.</summary>
    [HttpPost("{id:guid}/test")]
    [RequireOrgAdmin]
    [EnableRateLimiting("destination-test")]
    public async Task<IActionResult> Test(Guid id, CancellationToken ct)
    {
        if (Refuse() is { } refused) return refused;
        if (!await billing.CanSendDocumentsAsync(tenant.OrganisationId, ct)) return Conflict(new { error = "processing_paused" });
        var tested = await destinations.TestAsync(tenant.OrganisationId, id, ct, by: tenant.ClerkUserId, byEmail: ClerkClaims.Email(User));
        return tested is not ({ } result, var sentTo)
            ? NotFoundBody()
            : Ok(new { success = result.Success, message = result.ErrorMessage, responseCode = result.ResponseCode, sentTo });
    }
}
