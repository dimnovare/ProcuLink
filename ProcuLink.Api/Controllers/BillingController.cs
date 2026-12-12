// ProcuLink.Api/Controllers/BillingController.cs
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using ProcuLink.Api.Auth;
using ProcuLink.Api.Services;
using ProcuLink.Api.Services.Documents;
using ProcuLink.Core.Constants;
using ProcuLink.Core.Services;
using ProcuLink.Core.Services.Ai;
using ProcuLink.Infrastructure;
using ProcuLink.Infrastructure.Tenancy;

namespace ProcuLink.Api.Controllers;

[ApiController]
[Route("api/billing")]
public sealed class BillingController : ControllerBase
{
    private readonly IBillingService                    _billing;
    private readonly ICurrentTenantService              _tenant;
    private readonly IConfiguration                     _config;
    private readonly ILogger<BillingController>         _logger;
    private readonly ProcuLinkDbContext                 _db;
    private readonly IAiUsageTracker                    _aiUsage;
    private readonly DocumentEngineGate                 _engine;
    private readonly Stripe.IStripeClient?              _stripeClient; // test seam; null in production

    public BillingController(
        IBillingService            billing,
        ICurrentTenantService      tenant,
        IConfiguration             config,
        ILogger<BillingController> logger,
        ProcuLinkDbContext         db,
        IAiUsageTracker            aiUsage,
        DocumentEngineGate         engine,
        Stripe.IStripeClient?      stripeClient = null)
    {
        _billing = billing;
        _tenant  = tenant;
        _config  = config;
        _logger  = logger;
        _db      = db;
        _aiUsage = aiUsage;
        _engine   = engine;
        _stripeClient = stripeClient;
    }

    /// <summary>
    /// True when the event is about a subscription that is not the org's current one. Orgs are
    /// found by CUSTOMER id, and a customer who upgraded before plan changes updated the live
    /// subscription has a second one: its renewal must not set the plan back, its invoice must
    /// not bill overage again, and cancelling it must not revert the org to Pilot.
    /// </summary>
    private bool IsOtherSubscription(Core.Entities.Organisation org, string? subscriptionId, string eventType)
    {
        if (string.IsNullOrEmpty(org.StripeSubscriptionId) || org.StripeSubscriptionId == subscriptionId)
            return false;
        _logger.LogWarning("{EventType} for org {OrgId} IGNORED: subscription {SubId} is not the org's current {CurrentSubId}.",
            eventType, org.Id, subscriptionId, org.StripeSubscriptionId);
        return true;
    }

    // ── GET /api/billing/status ───────────────────────────────────────────

    [HttpGet("status")]
    [Authorize]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetStatus(CancellationToken ct)
    {
        var status = await _billing.GetStatusAsync(_tenant.OrganisationId, ct);
        return Ok(status);
    }

    // ── POST /api/billing/checkout ────────────────────────────────────────

    /// <summary>
    /// Administrators only: this commits the organisation to a recurring charge on a card the
    /// organisation already has on file. Money is the reason, not risk of data loss.
    /// An org with a live subscription is not sent to Checkout: its subscription moves to the new
    /// price at once (charged now, unused time credited) and the URL returned is the welcome page.
    /// </summary>
    [HttpPost("checkout")]
    [Authorize]
    [RequireOrgAdmin]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> CreateCheckout(
        [FromBody] CheckoutRequest request,
        CancellationToken ct)
    {
        var keys = StripeBillingMapping.PriceConfigKeys.Keys;
        if (!keys.Contains(request.Plan, StringComparer.OrdinalIgnoreCase))
            return BadRequest(new { error = $"Invalid plan '{request.Plan}'. Valid: {string.Join(", ", keys)}." });
        if (PlanConstants.IsDocumentPlan(request.Plan.ToLowerInvariant()) && !_engine.IsEnabled(_tenant.OrganisationId))
            return BadRequest(new { error = "plan_not_available" });

        var frontendUrl = GetPrimaryFrontendUrl();
        var billingInterval = NormalizeBillingInterval(request.BillingInterval);
        try
        {
            var url = await _billing.CreateCheckoutSessionAsync(
                _tenant.OrganisationId,
                request.Plan.ToLowerInvariant(),
                frontendUrl,
                billingInterval,
                ct);
            return Ok(new { url });
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    // ── POST /api/billing/portal ──────────────────────────────────────────

    /// <summary>
    /// Administrators only. This is where a subscription is CANCELLED — ProcuLink has no cancel
    /// endpoint of its own; it hands the caller a Stripe Billing Portal session and the portal does
    /// it. Cancelling stops every ingest path at once (upload, inbound email, IMAP, SFTP, S3 and
    /// the REST ingress API) and nothing is queued for later, so orders simply stop arriving. It is
    /// the single most destructive action available in the product, and it was reachable by any
    /// member.
    /// </summary>
    [HttpPost("portal")]
    [Authorize]
    [RequireOrgAdmin]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> CreatePortal(CancellationToken ct)
    {
        var returnUrl = $"{GetPrimaryFrontendUrl()}/settings";
        try
        {
            var url = await _billing.CreatePortalSessionAsync(_tenant.OrganisationId, returnUrl, ct);
            return Ok(new { url });
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    // ── POST /api/billing/pilot/request-extension ─────────────────────────

    [HttpPost("pilot/request-extension")]
    [Authorize]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<IActionResult> RequestExtension(CancellationToken ct)
    {
        await _billing.RequestPilotExtensionAsync(_tenant.OrganisationId, ct);
        return Ok(new { message = "Extension request received. Our team will be in touch within 1 business day." });
    }

    // ── GET /api/billing/ai-usage ─────────────────────────────────────────

    /// <summary>
    /// Returns the current calendar month's OpenAI token usage for the caller's
    /// organisation, plus the org's RESOLVED monthly cap (the allowance from
    /// <c>PlanConstants.GetAiMonthlyTokenAllowance</c> for the documents read this
    /// month, capped by <c>Ai:OpenAI:EmergencyMonthlyTokenBrake</c>).
    ///
    /// <para><b>No UI consumer exists.</b> This is a support endpoint, reached by curl with an
    /// org token when someone reports that AI extraction or mapping suggestions have gone quiet
    /// — the usual answer being that the month's token cap is spent. Nothing in the browser app
    /// calls it: there is no settings surface for AI usage, and no other frontend caller.</para>
    ///
    /// <para>This docstring used to claim it was "used by the settings UI". It was not, and had
    /// never been. A comment naming a consumer that does not exist is worse than no comment: it
    /// is read as evidence the surface is covered, so nobody goes looking, and the gap survives
    /// every review that trusts it. If a settings surface is ever built, say so here THEN. The
    /// endpoint-reachability guard records the same fact independently —
    /// <c>EndpointReachabilityGuardTests.UncalledPendingDecision</c> carries
    /// <c>GET /api/billing/ai-usage</c> as a decision owed, not as a wired surface.</para>
    /// </summary>
    [HttpGet("ai-usage")]
    [Authorize]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetAiUsage(CancellationToken ct)
    {
        var snapshot = await _aiUsage.GetCurrentAsync(_tenant.OrganisationId, ct);
        return Ok(new
        {
            tokensUsed  = snapshot.TokensUsed,
            tokensLimit = snapshot.TokensLimit,
            year        = snapshot.Year,
            month       = snapshot.Month,
        });
    }

    // ── POST /api/billing/webhook ─────────────────────────────────────────

    [HttpPost("webhook")]
    [AllowAnonymous]
    [CrossOrganisationRead(
        "Stripe webhook: the organisation is named by the event payload (customer/subscription id), " +
        "never by the caller. Stripe presents no bearer token, so today no tenant resolves and the " +
        "reads are unfiltered by accident. [AllowAnonymous] does not stop the JWT handler from " +
        "populating User, so a request that did arrive with a valid token would arm the context and " +
        "apply the subscription change against the wrong organisation's orders — silently, with a " +
        "200 back to Stripe. Declared so the safety is deliberate rather than incidental.")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> Webhook(CancellationToken ct)
    {
        string json;
        using (var reader = new StreamReader(Request.Body))
            json = await reader.ReadToEndAsync(ct);
        var signature = Request.Headers["Stripe-Signature"].FirstOrDefault();
        var secret    = _config["Stripe:WebhookSecret"] ?? string.Empty;

        if (string.IsNullOrEmpty(signature))
        {
            _logger.LogWarning("Stripe webhook rejected: missing Stripe-Signature header.");
            return BadRequest(new { error = "Missing signature." });
        }

        Stripe.Event stripeEvent;
        try
        {
            // throwOnApiVersionMismatch:false — decouple webhook ingest from the exact
            // Stripe API version the dashboard endpoint emits. Stripe.net pins the SDK to
            // a specific API version (51.1.0 → 2026-04-22.dahlia); the default (true) makes
            // ConstructEvent THROW when a delivered event's api_version differs, which the
            // catch below turns into a 400 → Stripe retries forever → plans never unlock
            // (silent billing failure) if the endpoint/account version ever drifts off the
            // SDK pin. The version string check is a separate step DOWNSTREAM of HMAC +
            // timestamp signature verification, so disabling it does NOT weaken signature
            // security — forged/mistimed events are still rejected (400). The fields we read
            // (session/subscription/invoice primitives + our own metadata) are stable across
            // dahlia versions; the one structurally-sensitive field
            // (invoice.Parent.SubscriptionDetails.SubscriptionId) is already null-guarded.
            stripeEvent = Stripe.EventUtility.ConstructEvent(
                json, signature, secret, throwOnApiVersionMismatch: false);
        }
        catch (Stripe.StripeException ex)
        {
            _logger.LogWarning("Stripe webhook signature validation failed: {Msg}", ex.Message);
            return BadRequest(new { error = "Invalid signature." });
        }

        // We no longer 400 on an api_version mismatch (see above), but a drift off the
        // SDK pin still signals a real misconfiguration (the dashboard endpoint or the
        // account-default API version moved away from what this build deserializes
        // against). Surface it as an actionable warning instead of swallowing it, so a
        // version drift is visible BEFORE some future nested-field shape change silently
        // breaks a handler. Events keep flowing either way.
        if (!string.Equals(stripeEvent.ApiVersion, Stripe.StripeConfiguration.ApiVersion,
                StringComparison.Ordinal))
        {
            _logger.LogWarning(
                "Stripe event {EventId} ({Type}) api_version {EventVersion} differs from the SDK " +
                "pin {SdkVersion} — the webhook endpoint/account API version has drifted; verify " +
                "handler field compatibility and realign the dashboard endpoint version.",
                stripeEvent.Id, stripeEvent.Type, stripeEvent.ApiVersion,
                Stripe.StripeConfiguration.ApiVersion);
        }

        try
        {
            await HandleStripeEventAsync(stripeEvent, ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unhandled exception processing Stripe event {EventId} ({Type})",
                stripeEvent.Id, stripeEvent.Type);
            return StatusCode(500);
        }

        return Ok();
    }

    // ── Webhook event dispatcher ──────────────────────────────────────────

    internal async Task HandleStripeEventAsync(Stripe.Event e, CancellationToken ct)
    {
        switch (e.Type)
        {
            case "checkout.session.completed":
                await HandleCheckoutCompletedAsync(e.Data.Object as Stripe.Checkout.Session, ct);
                break;

            case "customer.subscription.updated":
                // The payload is the subscription as it was when the event was made, so a late or
                // replayed event would apply an old state. Apply the subscription as Stripe has it
                // now: a failed read throws, the webhook answers 500 and Stripe retries.
                if (e.Data.Object is Stripe.Subscription updated)
                    await HandleSubscriptionUpdatedAsync(
                        await Subscriptions().GetAsync(updated.Id, cancellationToken: ct), e.Created, ct);
                break;

            case "customer.subscription.deleted":
                await HandleSubscriptionDeletedAsync(e.Data.Object as Stripe.Subscription, ct);
                break;

            case "invoice.created":
                // Period boundary: attach the just-closed period's order overage as
                // an invoice item BEFORE the invoice finalises. Idempotent per invoice.
                await HandleInvoiceCreatedAsync(e.Data.Object as Stripe.Invoice, ct);
                break;

            default:
                _logger.LogDebug("Ignored Stripe event {Type}", e.Type);
                break;
        }
    }

    internal async Task HandleCheckoutCompletedAsync(Stripe.Checkout.Session? session, CancellationToken ct)
    {
        if (session is null) return;

        session.Metadata.TryGetValue("org_id", out var orgIdStr);
        session.Metadata.TryGetValue("plan", out var plan);

        if (!Guid.TryParse(orgIdStr, out var orgId) || string.IsNullOrEmpty(plan))
        {
            _logger.LogWarning("checkout.session.completed: missing/invalid metadata (org_id={OrgId}, plan={Plan}) on session {SessionId}", orgIdStr, plan, session.Id);
            return;
        }

        var org = await _db.Organisations.FindAsync(new object[] { orgId }, ct);
        if (org is null)
        {
            _logger.LogWarning("checkout.session.completed: org {OrgId} not found — upgrade lost for session {SessionId}", orgId, session.Id);
            return;
        }

        // The subscription as Stripe has it now, not as it was when the session completed: a late or
        // replayed event for a subscription that has since ended must not put its plan back.
        var subscription = string.IsNullOrWhiteSpace(session.SubscriptionId)
            ? null
            : await Subscriptions().GetAsync(session.SubscriptionId, cancellationToken: ct);
        if (subscription is not null && !StripeBillingService.IsRunning(subscription))
        {
            _logger.LogInformation("checkout.session.completed for org {OrgId} IGNORED: subscription {SubId} is {Status}.",
                orgId, session.SubscriptionId, subscription.Status);
            return;
        }

        // A second paid Checkout while the org's subscription still runs: keep the one we track and
        // tell the operator, who refunds and cancels the second by hand. Nothing is cancelled here.
        if (!string.IsNullOrEmpty(org.StripeSubscriptionId) && org.StripeSubscriptionId != session.SubscriptionId
            && await IsRunningAsync(org.StripeSubscriptionId, ct))
        {
            _logger.LogCritical(
                "Org {OrgId} paid a second subscription {NewSubId} (customer {CustomerId}, session {SessionId}) while " +
                "{TrackedSubId} still runs. The tracked one is kept; refund and cancel the second by hand.",
                orgId, session.SubscriptionId, session.CustomerId, session.Id, org.StripeSubscriptionId);
            return;
        }

        var subscriptionStatus = subscription?.Status;
        var priceId = subscription?.Items?.Data?.FirstOrDefault()?.Price?.Id;
        var mappedPlan = StripeBillingMapping.MapPriceIdToPlan(_config, priceId) ?? plan;

        var fromPlan = org.Plan; // capture before mutation for analytics
        org.Plan = mappedPlan;
        // No subscription, or one still incomplete, stays Active as before.
        org.AccountStatus = StripeBillingMapping.MapStatusToAccountStatus(subscriptionStatus, AccountStatusConstants.Active);
        org.StripeCustomerId = session.CustomerId;
        org.StripeSubscriptionId = session.SubscriptionId;
        org.StripePriceId = priceId;
        org.StripeSubscriptionStatus = subscriptionStatus;
        org.BillingEmail = session.CustomerDetails?.Email;
        org.BillingUpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);

        _logger.LogInformation("Org {OrgId} upgraded to {Plan} via Stripe checkout {SessionId}",
            orgId, mappedPlan, session.Id);

        await _billing.EmitBillingUpgradedAsync(
            orgId:           orgId,
            fromPlan:        fromPlan ?? PlanConstants.Pilot,
            toPlan:          mappedPlan,
            stripeSessionId: session.Id,
            ct:              ct);
    }

    internal async Task HandleSubscriptionUpdatedAsync(Stripe.Subscription? sub, DateTime eventCreatedUtc, CancellationToken ct)
    {
        if (sub is null) return;

        var org = await _db.Organisations
            .FirstOrDefaultAsync(o => o.StripeCustomerId == sub.CustomerId, ct);
        if (org is null || IsOtherSubscription(org, sub.Id, "customer.subscription.updated")) return;
        // An ended subscription is the deleted event's to apply. With none tracked, applying it here
        // would put the ended plan back on the workspace.
        if (org.StripeSubscriptionId is null && !StripeBillingService.IsRunning(sub)) return;

        // ── Event-ordering guard ─────────────────────────────────────────────
        // Stripe does not guarantee webhook delivery order. Ignore any updated event whose
        // Stripe `created` is STRICTLY older than the last-applied one — otherwise a stale
        // past_due delivered after a newer active would overwrite Active with read-only
        // PastDue, freezing a paying, now-current customer until the daily reconcile heals
        // it (~24h). Equal timestamps (a redelivery of the SAME event) fall through and
        // re-apply idempotently. Compared in Stripe's clock (created vs created), so this is
        // orthogonal to signature-based webhook idempotency, which stays intact.
        if (org.LastStripeEventAt is DateTime lastApplied && eventCreatedUtc < lastApplied)
        {
            _logger.LogInformation(
                "Org {OrgId} subscription {SubId} update IGNORED: event created {EventCreated:o} predates last-applied " +
                "{LastApplied:o} (out-of-order Stripe delivery) — fresher state preserved.",
                org.Id, sub.Id, eventCreatedUtc, lastApplied);
            return;
        }

        var priceId = sub.Items.Data.FirstOrDefault()?.Price?.Id;
        var mappedPlan = StripeBillingMapping.MapPriceIdToPlan(_config, priceId);

        var fromPlan = org.Plan; // capture before mutation for analytics
        if (!string.IsNullOrEmpty(mappedPlan))
            org.Plan = mappedPlan;

        org.StripeSubscriptionId = sub.Id;
        org.StripePriceId = priceId;
        org.StripeSubscriptionStatus = sub.Status;
        org.AccountStatus = StripeBillingMapping.MapStatusToAccountStatus(sub.Status, org.AccountStatus);
        org.LastStripeEventAt = eventCreatedUtc; // advance the ordering watermark to this applied event
        org.BillingUpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);

        _logger.LogInformation("Org {OrgId} subscription {SubId} updated: status={Status}, plan={Plan}",
            org.Id, sub.Id, sub.Status, org.Plan);

        if (!string.IsNullOrEmpty(mappedPlan) && PlanConstants.IsDowngrade(fromPlan, mappedPlan))
        {
            await _billing.EmitBillingDowngradedAsync(
                orgId:    org.Id,
                fromPlan: fromPlan ?? PlanConstants.Pilot,
                toPlan:   mappedPlan,
                ct:       ct);
        }
        // A paid → paid upgrade now lands here (the live subscription's price changed), not in
        // checkout.session.completed, which still reports Pilot → paid.
        else if (!string.IsNullOrEmpty(mappedPlan) && fromPlan != PlanConstants.Pilot && PlanConstants.IsDowngrade(mappedPlan, fromPlan))
        {
            await _billing.EmitBillingUpgradedAsync(org.Id, fromPlan, mappedPlan, sub.Id, ct);
        }
    }

    internal async Task HandleSubscriptionDeletedAsync(Stripe.Subscription? sub, CancellationToken ct)
    {
        if (sub is null) return;

        var org = await _db.Organisations
            .FirstOrDefaultAsync(o => o.StripeCustomerId == sub.CustomerId, ct);
        if (org is null || IsOtherSubscription(org, sub.Id, "customer.subscription.deleted")) return;

        if (org.Plan == PlanConstants.Pilot && org.StripeSubscriptionId is null) return;

        // Before the org changes, so a failure here (webhook 500, Stripe retries) is retried in full.
        await InvoiceFinalYearlyOverageAsync(org.Id, sub, ct);

        var previousPlan = org.Plan; // capture before mutation for analytics
        org.Plan = PlanConstants.Pilot;
        org.AccountStatus = AccountStatusConstants.ReadOnly;
        org.StripeSubscriptionId = null;
        // Clear the price id in lock-step with the subscription id. BillingStatus.BillingInterval
        // is derived from THIS FIELD ALONE (StripeBillingService.GetBillingIntervalFromPriceId),
        // and a price that matches no configured *YearlyPriceId is reported as "monthly" on the
        // premise that a price on file means a subscription exists. Leaving it set here broke that
        // premise and made the billing screen say "Billed monthly" to a workspace whose
        // subscription had just ended. Matches DowngradeAsync in
        // StripeSubscriptionReconciliationService, which has always cleared both.
        org.StripePriceId = null;
        org.StripeSubscriptionStatus = "canceled";
        // Clear any reconcile-404 grace marker in lock-step with nulling the subscription id
        // (matches the reconciliation DowngradeAsync path). Leaving it set would create a
        // "phantom" org — no subscription id yet a stale past-grace flag — that the mass-
        // downgrade circuit breaker's numerator would keep counting every run.
        org.StripeReconciliationMissingSince = null;
        org.BillingUpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);

        _logger.LogInformation("Org {OrgId} subscription cancelled — reverted to frozen Pilot.", org.Id);

        var monthStart = new DateTime(DateTime.UtcNow.Year, DateTime.UtcNow.Month, 1, 0, 0, 0, DateTimeKind.Utc);
        var hadOrders = await _db.PurchaseOrders
            .AnyAsync(o => o.OrgId == org.Id && !o.IsSample && o.CreatedAt >= monthStart, ct);

        await _billing.EmitBillingCancelledAsync(
            orgId:              org.Id,
            previousPlan:       previousPlan,
            hadOrdersThisMonth: hadOrders,
            ct:                 ct);
    }

    /// <summary>
    /// On <c>invoice.created</c> (the period boundary for a subscription), bill the
    /// just-closed period's per-order overage as a Stripe invoice item, keyed on the
    /// BILLING PERIOD (not the invoice id) so a webhook replay — or a voided/re-issued
    /// invoice with a NEW id covering the same period — never double-bills. Only
    /// subscription invoices for an org we recognise are processed; all others are
    /// ignored. Never throws on the unconfigured/no-customer path and never blocks
    /// anything.
    /// </summary>
    internal async Task HandleInvoiceCreatedAsync(Stripe.Invoice? invoice, CancellationToken ct)
    {
        if (invoice is null) return;

        // Only meter subscription invoices (the recurring period close). One-off
        // (manual founder) invoices carry no subscription and must be skipped.
        // In Stripe.net 51 the subscription id moved under Parent.SubscriptionDetails.
        var subscriptionId = invoice.Parent?.SubscriptionDetails?.SubscriptionId;
        if (string.IsNullOrWhiteSpace(subscriptionId)) return;
        if (string.IsNullOrWhiteSpace(invoice.Id)) return;

        var org = await _db.Organisations
            .FirstOrDefaultAsync(o => o.StripeCustomerId == invoice.CustomerId, ct);
        if (org is null || IsOtherSubscription(org, subscriptionId, "invoice.created")) return;

        // Window of the period that just closed. Fall back to the current calendar
        // month if Stripe didn't populate the period fields.
        DateTime periodStart = invoice.PeriodStart == default
            ? new DateTime(DateTime.UtcNow.Year, DateTime.UtcNow.Month, 1, 0, 0, 0, DateTimeKind.Utc)
            : DateTime.SpecifyKind(invoice.PeriodStart, DateTimeKind.Utc);
        DateTime periodEnd = invoice.PeriodEnd == default
            ? DateTime.UtcNow
            : DateTime.SpecifyKind(invoice.PeriodEnd, DateTimeKind.Utc);

        // ── Yearly-subscription correctness: monthly windows, not the raw period ──
        // The order quota is a MONTHLY allowance on every paid plan regardless of the
        // payment interval. A monthly subscription's invoice period (~1 month) passes
        // through unchanged — single window keyed on periodStart, byte-identical to
        // the pre-yearly behaviour. A YEARLY subscription's renewal invoice spans ~12
        // months; counting the whole year's orders against the MONTHLY cap would
        // grotesquely over-bill, so multi-month periods are decomposed into
        // anchor-to-anchor month windows (exactly 12 for a yearly period) and each month
        // is computed + billed separately, each with its own period-based idempotency key.
        var windows = SplitBillingPeriodIntoMonthlyWindows(periodStart, periodEnd);

        // ── Attach overage items to THIS invoice when it is still a draft ────
        // invoice.created fires ~1h before auto-finalisation, so the invoice is
        // normally a draft and the overage items can be pinned onto the very
        // invoice that closes the period. Items created on the customer alone
        // sweep into the NEXT invoice — on a yearly subscription that is ~a year
        // of float, and after a cancellation the next invoice never comes, so the
        // item is stranded. Non-draft statuses (e.g. a replayed event processed
        // after finalisation would 400 on attach) fall back to the historical
        // customer-sweep behaviour with a warning. Idempotency keys are unchanged
        // in both paths.
        var attachToInvoiceId = invoice.Status == "draft" ? invoice.Id : null;
        if (attachToInvoiceId is null)
            _logger.LogWarning(
                "invoice.created for org {OrgId}: invoice {InvoiceId} status '{Status}' is not draft — " +
                "overage items (if any) will be created on the customer and sweep into the next invoice.",
                org.Id, invoice.Id, invoice.Status);

        await BillOverageWindowsAsync(org.Id, windows, attachToInvoiceId, ct);
    }

    /// <summary>
    /// A yearly subscription's overage is billed at renewal, and one that has ended never renews: bill
    /// the last period's overage now, with the same windows, meter and keys a renewal would use. Monthly
    /// subscriptions keep their final month waived, as the Terms say.
    /// </summary>
    private async Task InvoiceFinalYearlyOverageAsync(Guid orgId, Stripe.Subscription sub, CancellationToken ct)
    {
        var item = sub.Items?.Data?.FirstOrDefault();
        if (item?.Price?.Recurring?.Interval != "year" || item.CurrentPeriodStart == default) return;

        var windows = SplitBillingPeriodIntoMonthlyWindows(
            DateTime.SpecifyKind(item.CurrentPeriodStart, DateTimeKind.Utc),
            DateTime.SpecifyKind(sub.EndedAt ?? DateTime.UtcNow, DateTimeKind.Utc));
        var billed = await BillOverageWindowsAsync(orgId, windows, attachToInvoiceId: null, ct);
        if (billed.Any(r => r.StripeItemId is not null))
            await _billing.InvoicePendingOverageAsync(orgId, sub.Id, sub.DefaultPaymentMethodId, ct);
    }

    /// <summary>Bills each window's overage as one item keyed on the window start; returns each window's result.</summary>
    private async Task<List<OverageBillingResult>> BillOverageWindowsAsync(
        Guid orgId, IReadOnlyList<(DateTime Start, DateTime End)> windows, string? attachToInvoiceId, CancellationToken ct)
    {
        var results = new List<OverageBillingResult>();
        foreach (var (windowStart, windowEnd) in windows)
        {
            // Delivered-only meter (Billing:CountDeliveredOnly, default OFF): the flag and
            // its status filter live INSIDE ComputePeriodOverageOrdersAsync, so each monthly
            // window here automatically counts only orders that reached the supplier when
            // the flag is ON (creation-month attribution, evaluated at invoice time —
            // late deliveries after a period's invoice are never caught up). The
            // period-based idempotency keys below are intentionally UNCHANGED.
            // Each window is priced at the rate of the plan IT ran on (one item per window).
            var window = await _billing.ComputePeriodOverageOrdersAsync(
                orgId, windowStart, windowEnd, ct);
            var overageOrders = window.Units;
            if (overageOrders <= 0) continue;
            var amountEur = overageOrders * window.RateEur;

            // Idempotent: keyed on the BILLING PERIOD ("{orgId}:{periodStart:O}"), NOT the
            // invoice id. The same period maps to the same key, so the unique
            // (org_id, billing_key) row blocks a second charge even if Stripe emits a new
            // invoice id for the same/overlapping period (e.g. a voided + re-issued draft).
            var billingKey = BuildPeriodBillingKey(orgId, windowStart);
            // Draft invoice → attach overload (items land on THIS invoice);
            // otherwise the historical customer-sweep overload, byte-identical.
            var result = attachToInvoiceId is not null
                ? await _billing.BillOverageForInvoiceAsync(
                    orgId, billingKey, overageOrders, amountEur, attachToInvoiceId, ct)
                : await _billing.BillOverageForInvoiceAsync(
                    orgId, billingKey, overageOrders, amountEur, ct);

            _logger.LogInformation(
                "Overage for org {OrgId}: {Orders} orders, period={Period}, alreadyBilled={Already}, item={Item}",
                orgId, result.OverageOrders, billingKey, result.AlreadyBilled, result.StripeItemId);
            results.Add(result);
        }
        return results;
    }

    /// <summary>
    /// Splits an invoice billing period into per-month windows for overage metering,
    /// anchored on the subscription's ANCHOR DAY (the period start), not on calendar-month
    /// boundaries. A period no longer than a single month (≤ 32 days — every monthly Stripe
    /// anchor period) is returned UNCHANGED as one window, keeping the monthly billing path
    /// byte-identical. A longer period (a yearly/quarterly subscription) is cut into
    /// anchor-to-anchor months: each boundary is <c>periodStart.AddMonths(N)</c>, so a
    /// 12-month yearly period yields EXACTLY 12 windows.
    ///
    /// <para><b>Finding #10.</b> The prior implementation cut on UTC calendar-month
    /// boundaries; when the anchor day was not the 1st, it FRAGMENTED the anchor month into
    /// two partial windows (anchor-day → month-start, and month-start → anchor-day), giving
    /// 13 windows for a 12-month year. Because each window is metered against the FULL
    /// effective MONTHLY cap (independent of window length), those 13 windows granted 13
    /// monthly caps of overage headroom across a 12-month period — a silent revenue
    /// under-charge. Anchoring on the anchor day merges the two fragments into one window.</para>
    ///
    /// <para>Boundaries are computed from the ORIGINAL <paramref name="periodStart"/> (never
    /// incrementally) so an anchor day with no counterpart in a shorter month (e.g. the 31st
    /// in February) clamps via <see cref="DateTime.AddMonths"/> to that month's last valid day
    /// WITHOUT accumulating drift, and the next boundary returns to the anchor day. Each
    /// window's start feeds <see cref="BuildPeriodBillingKey"/>, so every month gets its own
    /// idempotency ledger row and a webhook replay (or a re-issued invoice for the same
    /// period) can never double-bill any month.</para>
    /// </summary>
    internal static IReadOnlyList<(DateTime Start, DateTime End)> SplitBillingPeriodIntoMonthlyWindows(
        DateTime periodStart,
        DateTime periodEnd)
    {
        // Single-month periods (all monthly subscriptions: 28–31 days, plus a safety
        // margin) pass through untouched — the monthly path stays byte-identical.
        if (periodEnd <= periodStart || (periodEnd - periodStart).TotalDays <= 32)
            return new[] { (periodStart, periodEnd) };

        var windows = new List<(DateTime Start, DateTime End)>();
        var cursor = periodStart;
        var monthsFromAnchor = 1;
        while (cursor < periodEnd)
        {
            // Next anchor-day boundary, computed from the ORIGINAL anchor (no drift).
            var nextAnchorBoundary = periodStart.AddMonths(monthsFromAnchor);
            var windowEnd = nextAnchorBoundary < periodEnd ? nextAnchorBoundary : periodEnd;
            windows.Add((cursor, windowEnd));
            cursor = windowEnd;
            monthsFromAnchor++;
        }
        return windows;
    }

    /// <summary>
    /// Period-based idempotency key for order overage: <c>{orgId}:{periodStart:O}</c>.
    /// Deriving the key from the billing period (rather than the Stripe invoice id)
    /// means a re-issued/recreated invoice for the same period maps to the same key,
    /// so the unique (org_id, billing_key) ledger row prevents a double-bill.
    /// </summary>
    internal static string BuildPeriodBillingKey(Guid orgId, DateTime periodStart) =>
        $"{orgId}:{DateTime.SpecifyKind(periodStart, DateTimeKind.Utc):O}";

    private Stripe.SubscriptionService Subscriptions() =>
        _stripeClient is null ? new Stripe.SubscriptionService() : new Stripe.SubscriptionService(_stripeClient);

    /// <summary>Whether Stripe still runs this subscription; a subscription Stripe no longer has does not run.</summary>
    private async Task<bool> IsRunningAsync(string subscriptionId, CancellationToken ct)
    {
        try
        {
            return StripeBillingService.IsRunning(await Subscriptions().GetAsync(subscriptionId, cancellationToken: ct));
        }
        catch (Stripe.StripeException ex) when (ex.HttpStatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return false;
        }
    }

    private static string NormalizeBillingInterval(string? billingInterval)
    {
        var value = (billingInterval ?? "monthly").Trim().ToLowerInvariant();
        return value == "yearly" ? "yearly" : "monthly";
    }

    private string GetPrimaryFrontendUrl()
    {
        var configured = _config["Frontend:Url"] ?? "http://localhost:8082";
        return configured
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault()
            ?.TrimEnd('/')
            ?? "http://localhost:8082";
    }
}

// ── Request DTOs ──────────────────────────────────────────────────────────

public record CheckoutRequest(string Plan, string? BillingInterval = null);
