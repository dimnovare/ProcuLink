using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using ProcuLink.Api.Middleware;
using ProcuLink.Api.Services;
using ProcuLink.Api.Tests.TestDoubles;
using ProcuLink.Core.Entities;
using ProcuLink.Infrastructure;
using Xunit;

namespace ProcuLink.Api.Tests.Middleware;

/// <summary>
/// Org resolution for real org_ ids and the softened resolve for user-id-keyed ("user_…") rows:
///   - real org_ present and a matching org exists → resolve it.
///   - real org_ present, NO match → PROVISION a fresh org (throttle + org_created path). A row
///     keyed by the caller's own user id is NEVER re-keyed into the organisation: joining an
///     organisation proves nothing about who runs it.
///   - NO org_ but sub present and a legacy org with ClerkOrgId == sub exists →
///     softened RESOLVE (no lockout for users still in the transition window).
///   - NO org_, sub present, no legacy org → fail closed (NEVER mint a new
///     sub-keyed tenant).
/// </summary>
public class TenantResolutionMiddlewareAdoptTests
{
    private static DbContextOptions<ProcuLinkDbContext> NewOptions() =>
        new DbContextOptionsBuilder<ProcuLinkDbContext>()
            .UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString())
            .Options;

    /// <summary>
    /// A context over the test's single in-memory store. Seeding, the request context handed to
    /// InvokeAsync, and the post-invoke assertions each get their OWN instance: the middleware
    /// arms the request context with ScopeToOrganisation at the end of InvokeAsync, and that
    /// refuses a context which has already resolved its model by running a query.
    /// </summary>
    private static ProcuLinkDbContext NewDb(DbContextOptions<ProcuLinkDbContext> options) =>
        new(options);

    private static TenantResolutionMiddleware NewMiddleware() =>
        new(next: _ => Task.CompletedTask,
            logger: NullLogger<TenantResolutionMiddleware>.Instance);

    private static DefaultHttpContext WithClaims(params Claim[] claims)
    {
        var ctx = new DefaultHttpContext();
        ctx.User = new ClaimsPrincipal(new ClaimsIdentity(claims, authenticationType: "test"));
        return ctx;
    }

    private static Organisation SeedOrg(string clerkOrgId, string name)
    {
        var now = DateTime.UtcNow;
        return new Organisation
        {
            Id             = Guid.NewGuid(),
            ClerkOrgId     = clerkOrgId,
            Name           = name,
            Slug           = name.ToLowerInvariant() + "-1234",
            Plan           = "operations",
            AccountStatus  = "active",
            CreatedAt      = now,
            TrialStartedAt = now,
        };
    }

    // 1. NO ADOPT: the caller's OWN user-id-keyed row is never re-keyed into an organisation.
    //    Joining an organisation must not hand the joiner's workspace to it; a new one is made.
    [Fact]
    public async Task InvokeAsync_NewOrg_CallersOwnSubKeyedRow_LeftUntouched_ProvisionsFresh()
    {
        var options = NewOptions();
        var personal = SeedOrg("user_U", "PersonalWorkspace");
        await using (var seed = NewDb(options))
        {
            seed.Organisations.Add(personal);
            await seed.SaveChangesAsync();
        }
        var personalId = personal.Id;

        var analytics = new FakeAnalyticsService();
        var ctx = WithClaims(
            new Claim("org_id", "org_NEW"),
            new Claim("org_slug", "team-co"),
            new Claim("sub", "user_U"));

        await using (var requestDb = NewDb(options))
        {
            await NewMiddleware().InvokeAsync(ctx, requestDb, analytics, options);
        }

        await using var db = NewDb(options);

        var still = await db.Organisations.AsNoTracking().SingleAsync(o => o.Id == personalId);
        Assert.Equal("user_U", still.ClerkOrgId);
        Assert.Equal("operations", still.Plan);

        var fresh = await db.Organisations.AsNoTracking().SingleAsync(o => o.ClerkOrgId == "org_NEW");
        Assert.NotEqual(personalId, fresh.Id);
        Assert.Equal("pilot", fresh.Plan);
        Assert.Equal(fresh.Id, (Guid)ctx.Items[CurrentTenantService.Items.OrganisationId]!);
        Assert.Equal("org_created", Assert.Single(analytics.CapturedEvents).EventName);
    }

    // 2. PROVISION FRESH: real org_, no personal tenant for this sub.
    [Fact]
    public async Task InvokeAsync_NewOrg_NoPersonalTenant_ProvisionsFresh()
    {
        var options = NewOptions();
        var analytics = new FakeAnalyticsService();
        var ctx = WithClaims(
            new Claim("org_id", "org_FRESH"),
            new Claim("org_slug", "fresh-co"),
            new Claim("sub", "user_NEW"));

        await using (var requestDb = NewDb(options))
        {
            await NewMiddleware().InvokeAsync(ctx, requestDb, analytics, options);
        }

        await using var db = NewDb(options);

        Assert.Equal(1, await db.Organisations.CountAsync());
        var created = await db.Organisations.AsNoTracking().SingleAsync();
        Assert.Equal("org_FRESH", created.ClerkOrgId);

        var ev = Assert.Single(analytics.CapturedEvents);
        Assert.Equal("org_created", ev.EventName);
        Assert.True(ctx.Items.ContainsKey(CurrentTenantService.Items.OrganisationId));
        Assert.Equal(created.Id, (Guid)ctx.Items[CurrentTenantService.Items.OrganisationId]!);
    }

    // 3. EXISTING org_ resolves directly — no provision, no analytics.
    [Fact]
    public async Task InvokeAsync_ExistingOrgId_Resolves_NoAdopt_NoAnalytics()
    {
        var options = NewOptions();
        var existing = SeedOrg("org_EXIST", "Existing");
        await using (var seed = NewDb(options))
        {
            seed.Organisations.Add(existing);
            await seed.SaveChangesAsync();
        }

        var analytics = new FakeAnalyticsService();
        var ctx = WithClaims(
            new Claim("org_id", "org_EXIST"),
            new Claim("sub", "user_x"));

        await using (var requestDb = NewDb(options))
        {
            await NewMiddleware().InvokeAsync(ctx, requestDb, analytics, options);
        }

        await using var db = NewDb(options);

        Assert.Equal(1, await db.Organisations.CountAsync());
        Assert.Empty(analytics.CapturedEvents);
        Assert.True(ctx.Items.ContainsKey(CurrentTenantService.Items.OrganisationId));
        Assert.Equal(existing.Id, (Guid)ctx.Items[CurrentTenantService.Items.OrganisationId]!);
    }

    // 4. SOFTENED RESOLVE: sub-only login (no org_id) with an existing legacy sub org.
    [Fact]
    public async Task InvokeAsync_SubOnly_ExistingLegacyOrg_SoftResolves()
    {
        var options = NewOptions();
        var legacy = SeedOrg("user_L", "LegacyTenant");
        await using (var seed = NewDb(options))
        {
            seed.Organisations.Add(legacy);
            await seed.SaveChangesAsync();
        }

        var analytics = new FakeAnalyticsService();
        var ctx = WithClaims(new Claim("sub", "user_L"));

        await using (var requestDb = NewDb(options))
        {
            await NewMiddleware().InvokeAsync(ctx, requestDb, analytics, options);
        }

        await using var db = NewDb(options);

        Assert.Equal(1, await db.Organisations.CountAsync());
        Assert.Empty(analytics.CapturedEvents);
        Assert.True(ctx.Items.ContainsKey(CurrentTenantService.Items.OrganisationId));
        Assert.Equal(legacy.Id, (Guid)ctx.Items[CurrentTenantService.Items.OrganisationId]!);
    }

    // 5. SUB-ONLY, no org, no legacy → fail closed, never mint a sub-keyed tenant.
    [Fact]
    public async Task InvokeAsync_SubOnly_NoOrg_FailsClosed()
    {
        var options = NewOptions();
        var analytics = new FakeAnalyticsService();
        var ctx = WithClaims(new Claim("sub", "user_LONELY"));

        await using (var requestDb = NewDb(options))
        {
            await NewMiddleware().InvokeAsync(ctx, requestDb, analytics, options);
        }

        await using var db = NewDb(options);

        Assert.Equal(0, await db.Organisations.CountAsync());
        Assert.Empty(analytics.CapturedEvents);
        Assert.False(ctx.Items.ContainsKey(CurrentTenantService.Items.OrganisationId));
    }

    // 6. NO CROSS-TENANT ADOPT: a different user's personal tenant is untouched;
    //    a fresh org is provisioned instead.
    [Fact]
    public async Task InvokeAsync_NewOrg_OtherUsersTenant_NotAdopted_ProvisionsFresh()
    {
        var options = NewOptions();
        var other = SeedOrg("user_OTHER", "OthersWorkspace");
        await using (var seed = NewDb(options))
        {
            seed.Organisations.Add(other);
            await seed.SaveChangesAsync();
        }
        var otherId = other.Id;

        var analytics = new FakeAnalyticsService();
        var ctx = WithClaims(
            new Claim("org_id", "org_NEW2"),
            new Claim("org_slug", "me-co"),
            new Claim("sub", "user_ME"));

        await using (var requestDb = NewDb(options))
        {
            await NewMiddleware().InvokeAsync(ctx, requestDb, analytics, options);
        }

        await using var db = NewDb(options);

        // Another user's row is UNTOUCHED.
        var otherStill = await db.Organisations.AsNoTracking()
            .SingleAsync(o => o.Id == otherId);
        Assert.Equal("user_OTHER", otherStill.ClerkOrgId);

        // A fresh org was provisioned for the org_NEW2 / user_ME login.
        Assert.Equal(2, await db.Organisations.CountAsync());
        var fresh = await db.Organisations.AsNoTracking()
            .SingleAsync(o => o.ClerkOrgId == "org_NEW2");
        var ev = Assert.Single(analytics.CapturedEvents);
        Assert.Equal("org_created", ev.EventName);
        Assert.True(ctx.Items.ContainsKey(CurrentTenantService.Items.OrganisationId));
        Assert.Equal(fresh.Id, (Guid)ctx.Items[CurrentTenantService.Items.OrganisationId]!);
    }
}
