using System.Net;
using System.Security.Claims;
using System.Text;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using ProcuLink.Api.Middleware;
using ProcuLink.Api.Services;
using ProcuLink.Api.Tests.TestDoubles;
using ProcuLink.Core.Constants;
using ProcuLink.Infrastructure;
using Xunit;

namespace ProcuLink.Api.Tests.Middleware;

/// <summary>One free trial per person: a new workspace by someone who has had a trial starts with it ended.</summary>
public class TenantResolutionMiddlewareTrialPerPersonTests
{
    private sealed class FakeClerk(Dictionary<string, string> emailByUser) : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(this, false) { BaseAddress = new Uri("https://api.clerk.com/v1/") };

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var user = request.RequestUri!.AbsolutePath.Replace("/v1/users/", "");
            var json = $$$"""{"email_addresses":[{"email_address":"{{{emailByUser[user]}}}","verification":{"status":"verified"}},{"email_address":"other@example.test","verification":{"status":"unverified"}}]}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
        }
    }

    private static async Task<Guid> ProvisionAsync(DbContextOptions<ProcuLinkDbContext> options, FakeClerk clerk, string clerkOrgId, string sub)
    {
        await using var requestDb = new ProcuLinkDbContext(options);
        var ctx = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("org_id", clerkOrgId), new Claim("sub", sub)], "test")),
        };
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Clerk:SecretKey"] = "sk_test_fake" }).Build();
        await new TenantResolutionMiddleware(_ => Task.CompletedTask, NullLogger<TenantResolutionMiddleware>.Instance)
            .InvokeAsync(ctx, requestDb, new FakeAnalyticsService(), options, clerk, config);
        await using var db = new ProcuLinkDbContext(options);
        return await db.Organisations.Where(o => o.ClerkOrgId == clerkOrgId).Select(o => o.Id).SingleAsync();
    }

    private static StripeBillingService Billing(ProcuLinkDbContext db) =>
        new(db, new ConfigurationBuilder().Build(), NullLogger<StripeBillingService>.Instance, new FakeAnalyticsService());

    [Fact]
    public async Task A_second_workspace_by_the_same_person_with_a_tagged_address_starts_with_the_trial_ended_until_an_admin_reopens_it()
    {
        var options = new DbContextOptionsBuilder<ProcuLinkDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        var clerk = new FakeClerk(new() { ["user_first"] = "Jane.Doe@Example.test", ["user_second"] = "jane.doe+test@example.test" });

        var first = await ProvisionAsync(options, clerk, "org_first", "user_first");
        var second = await ProvisionAsync(options, clerk, "org_second", "user_second");

        await using var db = new ProcuLinkDbContext(options);
        (await Billing(db).GetStatusAsync(first)).CanProcessOrders.Should().BeTrue("the first workspace gets the trial");
        var status = await Billing(db).GetStatusAsync(second);
        status.CanProcessOrders.Should().BeFalse();
        status.AccountStatus.Should().Be(AccountStatusConstants.TrialExpired);
        (await db.TrialGrants.SingleAsync()).FirstOrgId.Should().Be(first, "only the verified address is kept, as a hash, for the first workspace");

        // The admin trial override (POST /api/admin/organisations/{id}/limits) re-opens it with the full document allowance.
        (await db.Organisations.SingleAsync(o => o.Id == second)).TrialEndsAtOverride = DateTime.UtcNow.AddDays(30);
        await db.SaveChangesAsync();
        await Billing(db).MarkPilotExpiredIfNeededAsync(second);
        status = await Billing(db).GetStatusAsync(second);
        status.CanProcessOrders.Should().BeTrue();
        status.AccountStatus.Should().Be(AccountStatusConstants.Trialing);
        status.OrdersThisMonth.Should().Be(0);
        status.OrderLimit.Should().Be(PlanConstants.PilotOrderLimit);
    }
}
