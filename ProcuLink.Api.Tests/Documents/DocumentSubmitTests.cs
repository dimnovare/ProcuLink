using System.Text;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using ProcuLink.Core.Documents;
using ProcuLink.Core.Entities;
using ProcuLink.Core.Services;
using ProcuLink.Infrastructure;
using Xunit;

namespace ProcuLink.Api.Tests.Documents;

[Collection("postgres-container")]
public class DocumentSubmitTests : IClassFixture<DocumentEngineTestFactory>
{
    private readonly DocumentEngineTestFactory _factory;

    public DocumentSubmitTests(DocumentEngineTestFactory factory) => _factory = factory;

    private async Task<(IServiceScope Scope, Guid FlowId)> ScopeWithFlow(LimitCheckResult limit, Func<BillingStatus>? status = null)
    {
        var billing = new Mock<IBillingService>();
        billing.Setup(b => b.CheckOrderLimitAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync(limit);
        if (status is not null) billing.Setup(b => b.GetStatusAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync(status);
        var host = _factory.WithWebHostBuilder(b => b.ConfigureServices(s =>
        {
            s.AddScoped(_ => billing.Object);
        }));
        _factory.ClientFor(DocumentEngineTestFactory.OrgA);
        var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ProcuLinkDbContext>();
        var flow = new Flow { Id = Guid.NewGuid(), OrgId = DocumentEngineTestFactory.OrgA, Name = "Synthetic flow", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        db.Flows.Add(flow);
        await db.SaveChangesAsync();
        return (scope, flow.Id);
    }

    private static Task<FlowSubmitResult> Submit(IServiceScope scope, Guid flowId, string source, string? sourceRef) =>
        scope.ServiceProvider.GetRequiredService<IFlowDocumentSubmitter>().SubmitAsync(
            DocumentEngineTestFactory.OrgA, flowId, new MemoryStream(Encoding.UTF8.GetBytes("a,b\n1,2\n")),
            "rows.csv", "text/csv", source, sourceRef, null, CancellationToken.None);

    [Fact]
    public async Task Submit_over_the_plan_limit_refuses_and_stores_nothing()
    {
        var (scope, flowId) = await ScopeWithFlow(new LimitCheckResult(false, true, "pilot", 20));
        using var _ = scope;
        _factory.Storage.Invocations.Clear();

        var result = await Submit(scope, flowId, "email", "a@example.test");

        Assert.Equal("pilot_expired", result.Error);
        _factory.Storage.Verify(s => s.UploadAsync(It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        var db = scope.ServiceProvider.GetRequiredService<ProcuLinkDbContext>();
        Assert.False(await db.FlowDocuments.AnyAsync(d => d.FlowId == flowId));
    }

    [Fact]
    public async Task Submit_PausedPaidWorkspace_IsProcessingPaused()
    {
        var paused = new LimitCheckResult(false, false, "growth", 150);
        var (scope, flowId) = await ScopeWithFlow(paused);
        using var _ = scope;

        var result = await Submit(scope, flowId, "email", "a@example.test");

        var response = Assert.IsType<ObjectResult>(ProcuLink.Api.Controllers.IntakeResults.From(new StubController(), result, "Synthetic flow", []));
        Assert.Equal(429, response.StatusCode);
        Assert.Equal("processing_paused", result.Error);
        Assert.DoesNotContain("limit", paused.FlowPausedMessage);
    }

    private sealed class StubController : ControllerBase;

    [Fact]
    public async Task A_trial_refuses_its_21st_document_while_the_first_20_are_still_unread()
    {
        var others = 0;
        // Nothing read yet, so the status alone would let every file in; the cap is 20 on top of any unread file another test left.
        var (scope, flowId) = await ScopeWithFlow(new LimitCheckResult(true, false, "pilot", 20),
            () => new BillingStatus("pilot", "trialing", 0, 20 + others, 0, 1, null, null, false, false, false, true, true, null, null, 0, 0, false, false));
        using var _ = scope;
        var db = scope.ServiceProvider.GetRequiredService<ProcuLinkDbContext>();
        others = await db.FlowDocuments.Where(d => d.OrgId == DocumentEngineTestFactory.OrgA && !d.IsSample && d.ReadAt == null
            && (d.Status == DocumentStatus.Received || d.Status == DocumentStatus.Reading)).SumAsync(d => d.BillingUnits);
        var now = DateTime.UtcNow;
        db.FlowDocuments.AddRange(Enumerable.Range(1, 19).Select(i => new FlowDocument
        {
            Id = Guid.NewGuid(), OrgId = DocumentEngineTestFactory.OrgA, FlowId = flowId, FileName = $"synthetic-{i}.csv",
            BillingUnits = 1, Status = DocumentStatus.Received, CreatedAt = now, UpdatedAt = now,
        }));
        await db.SaveChangesAsync();

        Assert.Null((await Submit(scope, flowId, "upload", null)).Error);
        Assert.Equal("pilot_expired", (await Submit(scope, flowId, "upload", null)).Error);
    }

    [Fact]
    public async Task Submit_records_the_source()
    {
        var (scope, flowId) = await ScopeWithFlow(new LimitCheckResult(true, false, "growth", 150));
        using var _ = scope;

        var result = await Submit(scope, flowId, "email", "a@example.test");

        Assert.Null(result.Error);
        Assert.Equal("email", result.Document!.Source);
        Assert.Equal("a@example.test", result.Document.SourceRef);
    }
}
