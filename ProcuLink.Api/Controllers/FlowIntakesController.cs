using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using ProcuLink.Api.Auth;
using ProcuLink.Api.Jobs;
using ProcuLink.Api.Services.Documents;
using ProcuLink.Core.Documents;
using ProcuLink.Core.Services;
using ProcuLink.Infrastructure;

namespace ProcuLink.Api.Controllers;

[Authorize]
[ApiController]
[Route("api/flows/{flowId:guid}/intakes")]
public sealed class FlowIntakesController(
    ProcuLinkDbContext db, ICurrentTenantService tenant, DocumentEngineGate gate, FlowIntakeService intakes) : ControllerBase
{
    private IActionResult? Refuse() =>
        gate.IsEnabled(tenant.OrganisationId) ? null : StatusCode(403, new { error = "document_engine_not_enabled" });

    private const int MaxPickups = 10;

    private static IActionResult IntakeNotFound() => new NotFoundObjectResult(new { error = "intake_not_found" });

    /// <summary>The engine gate, then the flow: a flow of another organisation is a 404.</summary>
    private async Task<IActionResult?> Check(Guid flowId, CancellationToken ct)
    {
        if (Refuse() is { } refused) return refused;
        var orgId = tenant.OrganisationId;
        return await db.Flows.PersonFlows(orgId).AnyAsync(f => f.Id == flowId, ct)
            ? null
            : new NotFoundObjectResult(new { error = "flow_not_found" });
    }

    private IActionResult Rejected(IntakeException ex) => ex.Code switch
    {
        "intake_exists" or "intake_required" => Conflict(new { error = ex.Code }),
        _ => UnprocessableEntity(new { error = ex.Code, detail = ex.Detail }),
    };

    [HttpGet]
    public async Task<IActionResult> List(Guid flowId, CancellationToken ct) =>
        await Check(flowId, ct) ?? Ok(await intakes.ListAsync(tenant.OrganisationId, flowId, ct));

    [HttpPost]
    [RequireOrgAdmin]
    public async Task<IActionResult> Create(Guid flowId, [FromBody] IntakeRequest request, CancellationToken ct)
    {
        if (await Check(flowId, ct) is { } refused) return refused;
        // Each pickup polls a remote server on a schedule; an unbounded number per workspace is unbounded outbound load.
        if (IntakeKind.Pickups.Contains(request.Kind?.Trim().ToLowerInvariant() ?? "")
            && await db.FlowIntakes.CountAsync(i => i.OrgId == tenant.OrganisationId && IntakeKind.Pickups.Contains(i.Kind), ct) >= MaxPickups)
            return Rejected(new IntakeException("invalid_intake", $"You can have up to {MaxPickups} pickups in a workspace."));
        try
        {
            var saved = await intakes.SaveAsync(tenant.OrganisationId, flowId, null, request, ct);
            return Created($"/api/flows/{flowId}/intakes/{saved.Id}", await intakes.ToDtoAsync(saved, ct));
        }
        catch (IntakeException ex)
        {
            return Rejected(ex);
        }
    }

    [HttpPut("{id:guid}")]
    [RequireOrgAdmin]
    public async Task<IActionResult> Update(Guid flowId, Guid id, [FromBody] IntakeRequest request, CancellationToken ct)
    {
        if (await Check(flowId, ct) is { } refused) return refused;
        try
        {
            return Ok(await intakes.ToDtoAsync(await intakes.SaveAsync(tenant.OrganisationId, flowId, id, request, ct), ct));
        }
        catch (IntakeException ex)
        {
            return Rejected(ex);
        }
        catch (KeyNotFoundException)
        {
            return IntakeNotFound();
        }
    }

    [HttpDelete("{id:guid}")]
    [RequireOrgAdmin]
    public async Task<IActionResult> Delete(Guid flowId, Guid id, CancellationToken ct)
    {
        if (await Check(flowId, ct) is { } refused) return refused;
        try
        {
            return await intakes.DeleteAsync(tenant.OrganisationId, flowId, id, ct) is null ? IntakeNotFound() : NoContent();
        }
        catch (IntakeException ex)
        {
            return Rejected(ex);
        }
    }

    /// <summary>Opens the server, bucket or mailbox and counts the files waiting. Never claims or downloads.</summary>
    [HttpPost("{id:guid}/test")]
    [RequireOrgAdmin]
    public async Task<IActionResult> Test(
        Guid flowId, Guid id, [FromServices] FlowPickupJob pickup, [FromServices] FlowWebhookJob webhook, CancellationToken ct)
    {
        if (await Check(flowId, ct) is { } refused) return refused;
        try
        {
            if (await db.FlowIntakes.AnyAsync(i => i.OrgId == tenant.OrganisationId && i.FlowId == flowId && i.Id == id && i.Kind == IntakeKind.Api, ct))
            {
                var (ok, error, code) = await webhook.TestAsync(tenant.OrganisationId, flowId, id, ct);
                return Ok(new { success = ok, message = error, responseCode = code });
            }
            var (success, message) = await pickup.TestAsync(tenant.OrganisationId, flowId, id, ct);
            return Ok(new { success, message, responseCode = (int?)null });
        }
        catch (IntakeException ex)
        {
            return Rejected(ex);
        }
        catch (KeyNotFoundException)
        {
            return IntakeNotFound();
        }
    }

    [HttpPost("{id:guid}/new-address")]
    [RequireOrgAdmin]
    public async Task<IActionResult> NewAddress(Guid flowId, Guid id, CancellationToken ct)
    {
        if (await Check(flowId, ct) is { } refused) return refused;
        try
        {
            return Ok(await intakes.ToDtoAsync(await intakes.NewAddressAsync(tenant.OrganisationId, flowId, id, ct), ct));
        }
        catch (IntakeException ex)
        {
            return Rejected(ex);
        }
        catch (KeyNotFoundException)
        {
            return IntakeNotFound();
        }
    }
}
