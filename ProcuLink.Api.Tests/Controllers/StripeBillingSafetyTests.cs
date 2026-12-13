using System.Net;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using ProcuLink.Api.Controllers;
using ProcuLink.Api.Services;
using ProcuLink.Api.Services.Documents;
using ProcuLink.Api.Tests.TestDoubles;
using ProcuLink.Core.Constants;
using ProcuLink.Core.Entities;
using ProcuLink.Core.Services;
using ProcuLink.Core.Services.Ai;
using ProcuLink.Infrastructure;
using Stripe;
using Xunit;

namespace ProcuLink.Api.Tests.Controllers;

/// <summary>
/// Three ways Stripe and a workspace fell out of step: a late event put an ended subscription's plan
/// back, two paid Checkouts made two subscriptions, and a yearly subscription that ended never billed
/// the overage of its last year.
/// </summary>
public class StripeBillingSafetyTests
{
    /// <summary>A Stripe that knows some subscriptions by id and some on the customer; records every call.</summary>
    private sealed class FakeStripe : IStripeClient
    {
        public Dictionary<string, Subscription> ById { get; } = new();
        public List<Subscription> OnCustomer { get; } = new();
        public List<(HttpMethod Method, string Path, BaseOptions Options, RequestOptions Request)> Calls { get; } = new();

        public string ApiBase => "https://api.stripe.invalid";
        public string ApiKey => "sk_test_fake";
        public string ClientId => "ca_fake";
        public string ConnectBase => "https://connect.stripe.invalid";
        public string FilesBase => "https://files.stripe.invalid";
        public string MeterEventsBase => "https://meter-events.stripe.invalid";

        public Task<T> RequestAsync<T>(HttpMethod method, string path, BaseOptions options,
            RequestOptions requestOptions, CancellationToken cancellationToken = default) where T : IStripeEntity
        {
            Calls.Add((method, path, options, requestOptions));
            IStripeEntity answer = path switch
            {
                "/v1/customers" => new Customer { Id = "cus_new" },
                "/v1/checkout/sessions" => new Stripe.Checkout.Session { Id = "cs_test", Url = "https://checkout.test" },
                "/v1/subscriptions" => new StripeList<Subscription> { Data = OnCustomer.ToList(), HasMore = false },
                "/v1/invoices" => new Invoice { Id = "in_final", Status = "draft" },
                _ when path.StartsWith("/v1/invoices/") => new Invoice { Id = "in_final", Status = "open" },
                _ when path.StartsWith("/v1/subscriptions/") => ById.TryGetValue(path["/v1/subscriptions/".Length..], out var s)
                    ? s : throw new StripeException(HttpStatusCode.NotFound, null, "No such subscription"),
                _ => throw new NotSupportedException(path),
            };
            return Task.FromResult((T)answer);
        }

        public Task<Stream> RequestStreamingAsync(HttpMethod method, string path,
            BaseOptions options, RequestOptions requestOptions, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private static Subscription Sub(string id, string status, string interval = "month", DateTime? periodStart = null) => new()
    {
        Id = id,
        CustomerId = "cus_paid",
        Status = status,
        Items = new StripeList<SubscriptionItem>
        {
            Data = new List<SubscriptionItem>
            {
                new()
                {
                    Id = "si_1",
                    Price = new Price { Id = "price_growth_test", Recurring = new PriceRecurring { Interval = interval } },
                    CurrentPeriodStart = periodStart ?? new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc),
                },
            },
        },
    };

    private static IConfiguration Config() => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["Stripe:SecretKey"]     = "sk_test_fake",
        ["Stripe:GrowthPriceId"] = "price_growth_test",
    }).Build();

    private static async Task<(ProcuLinkDbContext Db, Guid OrgId)> OrgAsync(
        string plan, string status, string? customerId, string? subscriptionId)
    {
        var db = new ProcuLinkDbContext(new DbContextOptionsBuilder<ProcuLinkDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var orgId = Guid.NewGuid();
        db.Organisations.Add(new Organisation
        {
            Id = orgId, ClerkOrgId = $"org_{orgId:N}", Name = "Test Org", Slug = $"test-{orgId:N}",
            Plan = plan, AccountStatus = status, StripeCustomerId = customerId, StripeSubscriptionId = subscriptionId,
        });
        await db.SaveChangesAsync();
        return (db, orgId);
    }

    private static BillingController Controller(ProcuLinkDbContext db, IStripeClient stripe,
        IBillingService? billing = null, ILogger<BillingController>? logger = null) =>
        new(billing ?? new Mock<IBillingService>().Object, Mock.Of<ICurrentTenantService>(), Config(),
            logger ?? NullLogger<BillingController>.Instance, db, new Mock<IAiUsageTracker>().Object,
            new DocumentEngineGate(Microsoft.Extensions.Options.Options.Create(new DocumentEngineOptions())), stripe);

    [Fact]
    public async Task LateEvents_ApplyTheSubscriptionAsStripeHasItNow()
    {
        // A cancelled workspace: its subscription ended and the deleted event was applied.
        var (db, orgId) = await OrgAsync(PlanConstants.Pilot, AccountStatusConstants.ReadOnly, "cus_paid", null);
        var stripe = new FakeStripe();
        stripe.ById["sub_old"] = Sub("sub_old", "canceled");
        var ctrl = Controller(db, stripe);

        // Old events whose payloads still say the subscription runs.
        await ctrl.HandleStripeEventAsync(new Event
        {
            Type = "customer.subscription.updated", Created = DateTime.UtcNow.AddDays(-2),
            Data = new EventData { Object = Sub("sub_old", "active") },
        }, CancellationToken.None);
        await ctrl.HandleCheckoutCompletedAsync(new Stripe.Checkout.Session
        {
            Id = "cs_old", CustomerId = "cus_paid", SubscriptionId = "sub_old",
            Metadata = new Dictionary<string, string> { ["org_id"] = orgId.ToString(), ["plan"] = PlanConstants.Growth },
        }, CancellationToken.None);

        var org = await db.Organisations.AsNoTracking().SingleAsync(o => o.Id == orgId);
        org.Plan.Should().Be(PlanConstants.Pilot, "an ended subscription's plan must not come back");
        org.AccountStatus.Should().Be(AccountStatusConstants.ReadOnly);
        org.StripeSubscriptionId.Should().BeNull();

        // The control: a stale past_due payload for a subscription Stripe now reports active applies active.
        var (db2, orgId2) = await OrgAsync(PlanConstants.Growth, AccountStatusConstants.Active, "cus_paid", "sub_live");
        stripe.ById["sub_live"] = Sub("sub_live", "active");
        await Controller(db2, stripe).HandleStripeEventAsync(new Event
        {
            Type = "customer.subscription.updated", Created = DateTime.UtcNow,
            Data = new EventData { Object = Sub("sub_live", "past_due") },
        }, CancellationToken.None);
        (await db2.Organisations.AsNoTracking().SingleAsync(o => o.Id == orgId2)).AccountStatus
            .Should().Be(AccountStatusConstants.Active, "the subscription is applied as Stripe has it now");
    }

    [Fact]
    public async Task Checkout_UsesOneCustomer_AndRefusesWhileASubscriptionRunsOnIt()
    {
        var (db, orgId) = await OrgAsync(PlanConstants.Pilot, AccountStatusConstants.Trialing, null, null);
        var stripe = new FakeStripe();
        var svc = new StripeBillingService(db, Config(), NullLogger<StripeBillingService>.Instance, new FakeAnalyticsService(), stripe);

        // Two Checkout pages opened before either is paid: both on the one customer, made once.
        await svc.CreateCheckoutSessionAsync(orgId, PlanConstants.Growth, "https://app.test", "monthly");
        await svc.CreateCheckoutSessionAsync(orgId, PlanConstants.Growth, "https://app.test", "monthly");

        var created = stripe.Calls.Should().ContainSingle(c => c.Path == "/v1/customers").Subject;
        created.Request.IdempotencyKey.Should().Be($"customer:{orgId}");
        (await db.Organisations.AsNoTracking().SingleAsync(o => o.Id == orgId)).StripeCustomerId.Should().Be("cus_new");
        stripe.Calls.Where(c => c.Path == "/v1/checkout/sessions")
            .Select(c => ((Stripe.Checkout.SessionCreateOptions)c.Options).Customer)
            .Should().Equal("cus_new", "cus_new");

        // One page was paid; its webhook has not arrived yet. The next Checkout is refused.
        stripe.OnCustomer.Add(Sub("sub_first", "active"));
        var act = () => svc.CreateCheckoutSessionAsync(orgId, PlanConstants.Growth, "https://app.test", "monthly");
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("subscription_exists");
        stripe.Calls.Count(c => c.Path == "/v1/checkout/sessions").Should().Be(2, "no third Checkout was opened");
    }

    [Fact]
    public async Task ASecondPaidSubscription_KeepsTheTrackedOne_AndAlertsTheOperator()
    {
        var (db, orgId) = await OrgAsync(PlanConstants.Growth, AccountStatusConstants.Active, "cus_paid", "sub_first");
        var stripe = new FakeStripe();
        stripe.ById["sub_first"] = Sub("sub_first", "active");
        stripe.ById["sub_second"] = Sub("sub_second", "active");
        var logger = new Mock<ILogger<BillingController>>();

        await Controller(db, stripe, logger: logger.Object).HandleCheckoutCompletedAsync(new Stripe.Checkout.Session
        {
            Id = "cs_second", CustomerId = "cus_paid", SubscriptionId = "sub_second",
            Metadata = new Dictionary<string, string> { ["org_id"] = orgId.ToString(), ["plan"] = PlanConstants.Growth },
        }, CancellationToken.None);

        (await db.Organisations.AsNoTracking().SingleAsync(o => o.Id == orgId)).StripeSubscriptionId.Should().Be("sub_first");
        logger.Verify(l => l.Log(LogLevel.Critical, It.IsAny<EventId>(), It.Is<It.IsAnyType>((v, _) => v.ToString()!.Contains("sub_second")),
            It.IsAny<Exception?>(), It.IsAny<Func<It.IsAnyType, Exception?, string>>()), Times.Once);
        stripe.Calls.Should().NotContain(c => c.Method != HttpMethod.Get, "nothing is cancelled or refunded automatically");
    }

    [Theory]
    [InlineData("year", true)]
    [InlineData("month", false)]
    public async Task AnEndedYearlySubscription_InvoicesItsLastPeriodsOverage(string interval, bool invoiced)
    {
        var (db, orgId) = await OrgAsync(PlanConstants.Growth, AccountStatusConstants.Active, "cus_paid", "sub_y");
        var jan1 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var mar1 = new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc);
        var billing = new Mock<IBillingService>();
        billing.Setup(b => b.ComputePeriodOverageOrdersAsync(orgId, It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid _, DateTime s, DateTime _, CancellationToken _) => new OverageWindow(s == mar1 ? 4 : 0, 0.50m));
        billing.Setup(b => b.BillOverageForInvoiceAsync(orgId, It.IsAny<string>(), It.IsAny<int>(), It.IsAny<decimal>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid o, string key, int units, decimal _, CancellationToken _) =>
                new OverageBillingResult(o, key, units, units * 50L, AlreadyBilled: false, StripeItemId: "ii_final"));
        var ended = Sub("sub_y", "canceled", interval, jan1);
        ended.EndedAt = new DateTime(2026, 6, 15, 0, 0, 0, DateTimeKind.Utc);
        ended.DefaultPaymentMethodId = "pm_card";

        await Controller(db, new FakeStripe(), billing.Object).HandleSubscriptionDeletedAsync(ended, CancellationToken.None);

        var times = invoiced ? Times.Once() : Times.Never();
        billing.Verify(b => b.BillOverageForInvoiceAsync(orgId, BillingController.BuildPeriodBillingKey(orgId, mar1), 4, 2.00m,
            It.IsAny<CancellationToken>()), times, "March's overage, with the key a renewal would have used");
        billing.Verify(b => b.InvoicePendingOverageAsync(orgId, "sub_y", "pm_card", It.IsAny<CancellationToken>()), times);
        (await db.Organisations.AsNoTracking().SingleAsync(o => o.Id == orgId)).Plan.Should().Be(PlanConstants.Pilot);
    }

    [Fact]
    public async Task TheFinalOverageInvoice_IsKeyedOnTheSubscription_AndChargedAutomatically()
    {
        var (db, orgId) = await OrgAsync(PlanConstants.Pilot, AccountStatusConstants.ReadOnly, "cus_paid", null);
        var stripe = new FakeStripe();
        var svc = new StripeBillingService(db, Config(), NullLogger<StripeBillingService>.Instance, new FakeAnalyticsService(), stripe);

        await svc.InvoicePendingOverageAsync(orgId, "sub_y", "pm_card");

        var create = stripe.Calls.Should().ContainSingle(c => c.Path == "/v1/invoices").Subject;
        create.Request.IdempotencyKey.Should().Be("final-overage:sub_y");
        var options = create.Options.Should().BeOfType<InvoiceCreateOptions>().Subject;
        options.Customer.Should().Be("cus_paid");
        options.CollectionMethod.Should().Be("charge_automatically");
        options.PendingInvoiceItemsBehavior.Should().Be("include");
        options.DefaultPaymentMethod.Should().Be("pm_card");
        stripe.Calls.Should().ContainSingle(c => c.Path == "/v1/invoices/in_final/finalize");
    }
}
