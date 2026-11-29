using System.Globalization;
using System.Threading.RateLimiting;
using Hangfire;
using Hangfire.PostgreSql;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.IdentityModel.Tokens;
using ProcuLink.Api.Auth;
using ProcuLink.Api.Middleware;
using ProcuLink.Api.Services;
using ProcuLink.Api.Startup;
using ProcuLink.Api.Telemetry;
using ProcuLink.Core.Documents;
using ProcuLink.Core.Services;
using ProcuLink.Core.Services.Ai;
using ProcuLink.Core.Services.Delivery;
using ProcuLink.Core.Services.Erp;
using ProcuLink.Core.Services.Email;
using ProcuLink.Core.Services.Ingress;
using ProcuLink.Core.Services.Mapping;
using ProcuLink.Core.Services.Ocr;
using ProcuLink.Infrastructure.Services;
using ProcuLink.Infrastructure.Services.Ai;
using ProcuLink.Infrastructure.Services.Dispatchers;
using ProcuLink.Infrastructure.Services.Email;
using ProcuLink.Infrastructure.Services.Erp;
using ProcuLink.Infrastructure.Services.Ingress;
using ProcuLink.Infrastructure.Services.Ocr;
using ProcuLink.Infrastructure.Services.Security;
using ProcuLink.Infrastructure;
using ProcuLink.Infrastructure.Storage;
using ProcuLink.Transform.Output;
using ProcuLink.Transform.Parsing;
using Scalar.AspNetCore;
using Stripe;

var builder = WebApplication.CreateBuilder(args);

// ── Sentry error tracking (G6) — no-op when DSN is absent ────────────────
builder.WebHost.UseSentry(o =>
{
    o.Dsn = builder.Configuration["Sentry:Dsn"] ?? string.Empty;
    o.TracesSampleRate = 0.1; // 10 % of transactions
    // Breadcrumb level stays at Information ON PURPOSE. It is what makes a captured exception
    // diagnosable, and raising it would not close the leak anyway (a secret logged at Error ships
    // just as fast). The targeted fix is redaction — UseProcuLinkScrubbing below — not silence.
    o.MinimumBreadcrumbLevel = Microsoft.Extensions.Logging.LogLevel.Information;
    o.MinimumEventLevel = Microsoft.Extensions.Logging.LogLevel.Error;

    // Redact secrets out of breadcrumbs, event messages, exception values, Extra and the captured
    // request before anything leaves the process. Shared with ProcuLink.Worker so the two hosts
    // cannot drift; this subsumes the inbound-email ?token= rule that used to live inline here.
    o.UseProcuLinkScrubbing();

    // An expected refusal is not an error report.
    //
    // TenantNotResolvedException is CAUGHT and answered 503 + Retry-After by
    // TenantNotResolvedExceptionHandler. But Sentry's middleware is installed here, before the
    // request ever reaches UseExceptionHandler (the AddProblemDetails comment further down says
    // so), which means Sentry sees every throw regardless of whether anything handled it. Left
    // alone, EVERY new-organisation signup posts errors to the dashboard for a condition that is
    // normal, momentary and self-correcting — Clerk simply has not attached the organisation claim
    // to the session token yet. That is the noise that teaches people to stop reading Sentry, and
    // the smoke gate already reports these where they can be counted.
    //
    // Filtered by TYPE, deliberately, and not with SetBeforeSend: UseProcuLinkScrubbing above
    // installs one, Sentry's SetBeforeSend REPLACES rather than chains, and a second call here
    // would silently disable secret redaction. SentryScrubbingHostWiringTests already fails the
    // build if "SetBeforeSend" appears in either host's Program.cs — this filter is the mechanism
    // that does not fight that guard.
    //
    // Scope is exactly one type. Its sibling on ICurrentTenantService — the
    // UnauthorizedAccessException for "no sub claim found", meaning no authenticated user at all —
    // is a different condition that must keep reaching Sentry, and does.
    o.AddExceptionFilterForType<TenantNotResolvedException>();
});

// ── Stripe SDK ────────────────────────────────────────────────────────────
StripeConfiguration.ApiKey = builder.Configuration["Stripe:SecretKey"] ?? string.Empty;
// API-version determinism: Stripe.net pins outgoing calls to the API version its
// release was compiled against (this is Stripe.net 51.1.0 — the package version in
// ProcuLink.Api.csproj IS the pin), so outgoing requests do NOT drift with the
// account-default version. We deliberately do NOT set StripeConfiguration.ApiVersion
// to a hand-typed string: forcing a version newer/older than the SDK's models would
// risk webhook/response deserialization drift. The one thing to keep in lock-step is
// the Stripe webhook endpoint's API version in the dashboard — see the Stripe go-live
// runbook (docs/deployment). AppInfo just tags ProcuLink in Stripe's request logs.
StripeConfiguration.AppInfo = new AppInfo { Name = "ProcuLink", Url = "https://proculink.eu" };

// ── Database ───────────────────────────────────────────────────────────────
// Cap the Npgsql pool in code so it applies regardless of the env-injected
// connection string (prod string comes from Railway env). Without an explicit
// ceiling each process would use Npgsql's default Maximum Pool Size of 100, so
// API + Worker = two ~100-conn pools, well past Neon's ~100-connection cap.
// API gets 30 (it serves HTTP + enqueues Hangfire jobs); the Worker (WorkerCount=10)
// gets 20. ConnectionIdleLifetime returns idle pooled connections to Neon so the
// pool doesn't pin its ceiling. Existing settings in the string are preserved.
// Time-boxed diagnostic: record database faults against the in-flight request so the
// middleware below can say whether that request survived them. See DatabaseFaultOutcome.
builder.Services.AddSingleton<ProcuLink.Api.Middleware.DatabaseFaultOutcome.ConnectionObserver>();
builder.Services.AddSingleton<ProcuLink.Api.Middleware.DatabaseFaultOutcome.TransactionObserver>();
builder.Services.AddDbContext<ProcuLinkDbContext>((sp, options) =>
    // Read the connection string LAZILY here (per DbContext creation, after the host is
    // built) so WebApplicationFactory integration tests that override
    // ConnectionStrings:DefaultConnection are honoured. An eager read at builder-config
    // time would capture the pre-override (empty) value. The pool ceiling is applied via
    // BuildPooledConnectionString.
    options.UseNpgsql(BuildPooledConnectionString(
            builder.Configuration.GetConnectionString("DefaultConnection"), maxPoolSize: 30))
        .AddInterceptors(
            sp.GetRequiredService<ProcuLink.Api.Middleware.DatabaseFaultOutcome.ConnectionObserver>(),
            sp.GetRequiredService<ProcuLink.Api.Middleware.DatabaseFaultOutcome.TransactionObserver>()));

static string? BuildPooledConnectionString(string? raw, int maxPoolSize)
{
    if (string.IsNullOrWhiteSpace(raw))
        return raw;

    var b = new Npgsql.NpgsqlConnectionStringBuilder(raw);
    // Only impose a pool ceiling when pooling is actually enabled. If a caller
    // explicitly disabled pooling (e.g. integration tests that run a background
    // MigrateAsync and must avoid connection multiplexing), leave the string as-is —
    // setting Max Pool Size with Pooling=false is meaningless and Npgsql treats the
    // builder as non-pooling, so we must not override the caller's intent.
    if (!b.Pooling)
        return raw;

    b.MaxPoolSize = maxPoolSize;
    b.ConnectionIdleLifetime = 60;   // seconds an idle pooled conn lives before close
    b.ConnectionPruningInterval = 10; // seconds between idle-pruning sweeps
    return b.ConnectionString;
}

// ── DataProtection ─────────────────────────────────────────────────────────
// Persist the key ring to Postgres so keys survive container restarts and are
// shared across multiple API instances (anti-forgery tokens, auth cookies,
// any IDataProtector consumer). Without this Railway logs:
//   "Storing keys in a directory '/root/.aspnet/DataProtection-Keys' that may
//    not be persisted outside of the container."
//
// SetApplicationName isolates this app from any sibling .NET app that might
// share the same DB in the future. Encryption-at-rest is layered on top via
// AesGcmXmlEncryptor when DataProtection:EncryptionKey is configured —
// otherwise the keys persist in clear XML in the DB (acceptable for dev).
builder.Services.AddDataProtection()
    .PersistKeysToDbContext<ProcuLinkDbContext>()
    .SetApplicationName("ProcuLink");

if (!string.IsNullOrWhiteSpace(builder.Configuration["DataProtection:EncryptionKey"]))
{
    // No AddTransient<AesGcmXmlDecryptor> here, deliberately. One used to sit on
    // this line and did nothing: the key ring names the decryptor type in its XML
    // and DataProtection builds it with its own activator, which never looks in the
    // service collection. The decryptor's IServiceProvider constructor is what makes
    // it constructible — see the comment on it.
    builder.Services.Configure<KeyManagementOptions>(options =>
    {
        options.XmlEncryptor = new AesGcmXmlEncryptor(builder.Configuration);
    });
}

// ── Authentication — Clerk JWT Bearer + API Key ───────────────────────────
// Authorized parties (Clerk `azp`) = this app's frontend origin(s), same source as CORS below.
// Binds session tokens to this application (see ClerkTokenValidation / OnTokenValidated).
// The localhost dev origins are accepted only in Development; any other host names its
// origins through Frontend:Url.
var authorizedParties = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
if (builder.Environment.IsDevelopment())
{
    authorizedParties.Add("http://localhost:3000");   // Next.js default dev port
    authorizedParties.Add("http://localhost:8082");   // ProcuLink frontend dev port
}
foreach (var origin in (builder.Configuration["Frontend:Url"] ?? string.Empty)
             .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
    authorizedParties.Add(origin);

var enableQaAuthBypass =
    builder.Environment.IsDevelopment()
    && string.Equals(
        builder.Configuration["PROCULINK_QA_BYPASS_AUTH"],
        "true",
        StringComparison.OrdinalIgnoreCase);

var authBuilder = builder.Services.AddAuthentication(options =>
{
    options.DefaultChallengeScheme = enableQaAuthBypass
        ? QaBypassAuthenticationHandler.SchemeName
        : JwtBearerDefaults.AuthenticationScheme;
    // Off /mcp the policy scheme forwards to Jwt, so the app API authenticates exactly as before.
    options.DefaultAuthenticateScheme = enableQaAuthBypass ? options.DefaultChallengeScheme : ProcuLink.Api.Mcp.McpSetup.PolicyScheme;
});

if (enableQaAuthBypass)
{
    authBuilder.AddScheme<AuthenticationSchemeOptions, QaBypassAuthenticationHandler>(
        QaBypassAuthenticationHandler.SchemeName,
        _ => { });
}
else
{
    authBuilder.AddJwtBearer(options =>
    {
        options.Authority = builder.Configuration["Clerk:Authority"];
        // Keep the raw "sub" claim: without MapInboundClaims=false it is renamed to
        // ClaimTypes.NameIdentifier before reaching HttpContext.User, which would break
        // the analytics userId (and any sub-based lookup).
        options.MapInboundClaims = false;
        options.TokenValidationParameters = new TokenValidationParameters
        {
            // Clerk session tokens carry `azp` (authorized party), not a standard `aud`, so
            // ASP.NET audience validation is off and the binding is enforced via `azp` below.
            ValidateAudience = false,
            NameClaimType = "sub",
        };
        options.Events = new JwtBearerEvents
        {
            OnTokenValidated = context =>
            {
                var azp = context.Principal?.FindFirst("azp")?.Value;
                if (!ClerkTokenValidation.IsAuthorizedParty(azp, authorizedParties))
                    context.Fail("Token 'azp' is not an authorized party for this application.");
                return Task.CompletedTask;
            },
        };
    });
    ProcuLink.Api.Mcp.McpSetup.AddProcuLinkMcpAuth(authBuilder, builder.Configuration, JwtBearerDefaults.AuthenticationScheme);
}

authBuilder.AddScheme<ApiKeyAuthOptions, ApiKeyAuthHandler>("ApiKey", _ => { });
ProcuLink.Api.Mcp.McpSetup.AddProcuLinkMcp(builder.Services);

builder.Services.AddAuthorization();

// ── Platform-admin allowlist (owner/admin cross-tenant surface) ────────────
// Reads Admin:UserIds / Admin:Emails (env Admin__UserIds / Admin__Emails).
// Consumed by [AdminOnly] on AdminController. Fails closed when both are unset.
builder.Services.AddSingleton<ProcuLink.Api.Auth.AdminAllowlist>();

// ── Forwarded headers — restore the real client IP behind the Railway edge ─
// Railway's edge proxy terminates TLS and forwards plain HTTP to this
// container, so without forwarded-header processing EVERY external caller
// shares the proxy's connection IP. That collapses all IP-partitioned
// rate-limit buckets below (webhook 120/min, global 300/min) into one shared
// partition — a single abuser exhausts the bucket for every webhook sender —
// and guts the IP axis of TenantResolutionMiddleware's trial-farming throttle.
//
// TRUST DECISION (documented per the 2026-06-12 audit, item 10): Railway does
// not publish a pinnable edge IP range, so KnownNetworks/KnownProxies cannot
// be populated — we CLEAR both (the loopback-only defaults would otherwise
// make the middleware a silent no-op behind Railway) and compensate with
// ForwardLimit = 1: only the RIGHT-MOST X-Forwarded-For entry — the one the
// Railway edge itself appends with the real client address — is consumed.
// Railway always terminates in front of this container in production, so a
// caller who sends a forged X-Forwarded-For header only pushes their fake
// values further left where they are never read. Even in the hypothetical
// case of a direct-to-container connection, a spoofed header merely lets the
// caller pick a DIFFERENT rate-limit partition for themselves — it cannot
// escape limiting (every partition stays bounded by the same window), cannot
// impersonate an authenticated caller (partitioning prefers the Clerk `sub`
// claim), and no auth, routing, or tenancy decision reads the client IP.
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    options.ForwardLimit = 1;
    options.KnownNetworks.Clear();
    options.KnownProxies.Clear();
});

// ── Rate limiting (P2-4) ───────────────────────────────────────────────────
// Named per-user fixed-window policies for expensive / cost-bearing / abusable
// endpoints, PLUS a global fallback limiter so every endpoint has a backstop.
//
// Partition key: Clerk `sub` claim first (so an authenticated user is limited as
// themselves regardless of source IP), then the remote IP for unauthenticated-ish
// callers (ApiKey ingress), then a shared "anonymous" bucket as the last resort.
// Helper below keeps this consistent across policies.
//
// Controllers opt into a named policy with [EnableRateLimiting("<name>")];
// the global limiter applies to everything not otherwise rejected.
builder.Services.AddRateLimiter(options =>
{
    // SCALE-GATED CONSTRAINT: these are PROCESS-LOCAL fixed-window limiters — each API
    // replica holds its own in-memory counters. With one API replica (today's deploy)
    // the published limits are exact. The moment we scale the API to N replicas the
    // effective per-partition ceiling becomes ~N× the configured value (a partition can
    // hit each replica's independent window). The limits below are tuned conservatively
    // so this is acceptable headroom, not a correctness hole, but REVISIT before running
    // multiple API replicas: back the limiters with a distributed store (e.g. Redis) so
    // the window is shared. See docs/audit/2026-06-12-scale-gated-constraints.md.
    //
    // sub → IP → "anonymous": authenticated callers are limited per-user; the
    // unauthenticated ApiKey-ingress surface is limited per source IP.
    static string PartitionKey(HttpContext ctx) =>
        ctx.User.FindFirst("sub")?.Value
        ?? ctx.Connection.RemoteIpAddress?.ToString()
        ?? "anonymous";

    // Fallback wait advertised when the lease carries no RetryAfter metadata.
    // Every window declared below is 60 seconds, so a caller told to wait this
    // long is never told to come back before the window can possibly have rolled.
    const int DefaultRetryAfterSeconds = 60;

    static RateLimitPartition<string> Window(HttpContext ctx, string prefix, int permit, int seconds) =>
        WindowFor(ctx, prefix, PartitionKey(ctx), permit, seconds);

    static RateLimitPartition<string> WindowFor(HttpContext ctx, string prefix, string key, int permit, int seconds) =>
        RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: $"{prefix}:{key}",
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = permit,
                Window = TimeSpan.FromSeconds(seconds),
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                QueueLimit = 0   // reject immediately — no queuing
            });

    // Per-user fixed-window policy for the upload endpoint. Bulk PO upload is a
    // first-class flow — a procurement team legitimately drops a daily batch of
    // dozens of POs at once — so 20/min was too tight (it tripped on a ~24-file
    // drop and the client mislabeled the 429 as "Plan limit reached"). 60/min
    // comfortably covers a real batch while staying a safe abuse ceiling (each
    // upload enqueues one parse job; well under the global 300/min backstop). The
    // client also paces + retries on a throttle, so larger batches self-throttle.
    options.AddPolicy("upload", ctx => Window(ctx, "upload", permit: 60, seconds: 60));

    // AI mapping / schema-inference / suggestion endpoints call paid LLM APIs.
    // Tighter cap protects the OpenAI bill and latency budget.
    options.AddPolicy("ai", ctx => Window(ctx, "ai", permit: 15, seconds: 60));

    // Signed-URL / artifact-download generation. Each call mints a pre-signed R2
    // URL; cap so the surface can't be used to bulk-mint download links.
    options.AddPolicy("signed-url", ctx => Window(ctx, "signed-url", permit: 60, seconds: 60));

    // The anonymous support contact form feeds an outbound email sender, so it
    // is a spam/amplification + SMTP-cost vector. Nobody legitimately files
    // more than a handful of tickets a minute — keep this tight.
    options.AddPolicy("support", ctx => Window(ctx, "support", permit: 5, seconds: 60));

    // The Peppol receiver lookup makes outbound DNS + SMP calls to third parties: a per-user cap so it is never a scanner.
    options.AddPolicy("peppol-lookup", ctx => Window(ctx, "peppol-lookup", permit: 30, seconds: 60));

    // A destination test is a real send at our cost (an email goes from our domain). Per WORKSPACE, so more admins are not
    // more sends: plenty for a person pressing Test, useless for bulk mail. A bucket of 5 that refills one every 2 minutes:
    // 5 at once, then about 30 an hour. Only an admin's request counts: the limiter runs before the admin gate, and a member
    // (refused 403 there) must not spend the admins' tests.
    options.AddPolicy("destination-test", ctx => !RequireOrgAdminAttribute.IsAdmin(ctx) ? RateLimitPartition.GetNoLimiter("destination-test:refused") : RateLimitPartition.GetTokenBucketLimiter(
        "destination-test:" + (ctx.Items[CurrentTenantService.Items.OrganisationId] is Guid org ? org.ToString() : PartitionKey(ctx)),
        _ => new TokenBucketRateLimiterOptions
        {
            TokenLimit = 5, TokensPerPeriod = 1, ReplenishmentPeriod = TimeSpan.FromMinutes(2), AutoReplenishment = true, QueueLimit = 0,
        }));

    // Global backstop: every request (including ones with no named policy) is
    // bounded per partition. Generous so it never bites normal usage, but it
    // closes the "endpoint with no [EnableRateLimiting]" gap.
    options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(ctx =>
        Window(ctx, "global", permit: 300, seconds: 60));

    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

    // A 429 from this limiter is TRANSIENT — the partition refills on a fixed
    // window — but the rejection said only "retry shortly", which a client cannot
    // act on. Every caller therefore had to guess: the upload workbench hard-codes
    // [15s, 35s, 61s] because 61s is the longest window here, and every other
    // surface treated the 429 as permanent and simply stopped.
    //
    // The limiter already knows the answer. FixedWindowRateLimiter publishes the
    // time until the window rolls as RetryAfter lease metadata; we send it as the
    // standard header AND in the body. The body copy stays byte-identical because
    // UploadWorkbench.getLimitCode sniffs it to tell a speed throttle apart from a
    // plan cap — changing the words there would silently relabel a throttle as
    // "Plan limit reached".
    options.OnRejected = async (context, ct) =>
    {
        var retryAfter = context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var window)
            ? (int)Math.Ceiling(window.TotalSeconds)
            : DefaultRetryAfterSeconds;
        // Never advertise an instant retry: a 0 invites the tight loop the limiter exists to stop.
        retryAfter = Math.Max(1, retryAfter);

        context.HttpContext.Response.Headers.RetryAfter = retryAfter.ToString(CultureInfo.InvariantCulture);
        context.HttpContext.Response.ContentType = "application/json";
        await context.HttpContext.Response.WriteAsJsonAsync(
            new
            {
                // A refused destination test says so with a code; every other throttle keeps the sentence.
                error = context.HttpContext.GetEndpoint()?.Metadata.GetMetadata<EnableRateLimitingAttribute>()?.PolicyName == "destination-test"
                    ? "test_limit"
                    : "Rate limit exceeded. Please slow down and retry shortly.",
                retryAfterSeconds = retryAfter,
            }, ct);
    };
});

// ── Hangfire (C1/C2) ───────────────────────────────────────────────────────
var connectionString = builder.Configuration.GetConnectionString("DefaultConnection")!;
builder.Services.AddHangfire(cfg => cfg
    .SetDataCompatibilityLevel(CompatibilityLevel.Version_180)
    .UseSimpleAssemblyNameTypeSerializer()
    .UseRecommendedSerializerSettings()
    .UsePostgreSqlStorage(c => c.UseNpgsqlConnection(connectionString),
        new PostgreSqlStorageOptions { InvisibilityTimeout = TimeSpan.FromMinutes(30) }));
// No AddHangfireServer here — the Worker process is the sole Hangfire executor.
// The API only enqueues jobs; running a server here would cause it to try to
// deserialize ProcuLink.Worker types (e.g. WorkerHeartbeatJob) that it can't load.

// Register the Hangfire monitoring API so OpsHealthService can read server heartbeats.
// JobStorage is registered as a singleton by AddHangfire; we expose IMonitoringApi
// as a scoped factory wrapper (GetMonitoringApi() is cheap — one lock-free snapshot).
builder.Services.AddScoped<Hangfire.Storage.IMonitoringApi>(sp =>
    sp.GetRequiredService<Hangfire.JobStorage>().GetMonitoringApi());

// Hangfire's own record of when each RECURRING job last executed. The Worker registers the same
// type for the SFTP/S3 pull-freshness signal; the API needs it for RecurringJobDispatcherHealthCheck,
// which is the only automated way to tell "the Worker's dispatcher is wedged" from "the Worker is
// beating" — the server heartbeat cannot separate them. SINGLETON because the health-check system
// resolves checks as singletons; the type takes an OPTIONAL JobStorage and falls back to
// JobStorage.Current, so it resolves either way.
builder.Services
    .AddSingleton<ProcuLink.Core.Services.Alerting.IRecurringJobLastExecutionSource,
                  ProcuLink.Infrastructure.Services.Alerting.HangfireRecurringJobLastExecutionSource>();

// ── HTTP client for webhook delivery ──────────────────────────────────────
// SSRF: the "delivery" client sends to tenant-supplied URLs (ErplyConnector /
// DirectoConnector, and any future CreateClient("delivery") user). Attach the
// SAME connect-time-revalidating primary handler the HTTP dispatcher + webhook
// job already build, so a tenant URL pointing at a private/metadata IP (e.g.
// http://169.254.169.254/…) is rejected at TCP connect. The factory resolves the
// singleton OutboundRequestGuard lazily, so DI registration order is irrelevant.
builder.Services.AddHttpClient("delivery", c =>
{
    c.Timeout = TimeSpan.FromSeconds(30);
})
.ConfigurePrimaryHttpMessageHandler(sp =>
    sp.GetRequiredService<OutboundRequestGuard>().CreateGuardedHttpHandler());

// ── Tenant service ─────────────────────────────────────────────────────────
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<ICurrentTenantService, CurrentTenantService>();

// ── MVC / Controllers ──────────────────────────────────────────────────────
builder.Services.AddControllers();

// ── RFC-7807 ProblemDetails (P1-2) ─────────────────────────────────────────
// Backs the global exception handler below so unhandled exceptions return a
// structured application/problem+json body instead of a raw 500 / HTML page.
// The handler (UseExceptionHandler) never leaks a stack trace in Production —
// see the pipeline section. Sentry's middleware still captures the exception
// because it is installed via UseSentry() before the request reaches the
// exception handler (the handler runs INSIDE Sentry's scope, so Sentry sees
// the throw before we convert it to a ProblemDetails response).
builder.Services.AddProblemDetails(options =>
{
    options.CustomizeProblemDetails = ctx =>
    {
        // Stable correlation id for support / Sentry triage — safe in every env.
        ctx.ProblemDetails.Extensions["traceId"] = ctx.HttpContext.TraceIdentifier;

        // Developer-only: surface the exception message + stack as extensions so
        // local debugging is not blind. Gated on Development — NEVER in Production,
        // so no stack trace is ever leaked to clients in prod.
        if (ctx.HttpContext.RequestServices
                .GetRequiredService<IHostEnvironment>().IsDevelopment())
        {
            var ex = ctx.HttpContext.Features
                .Get<Microsoft.AspNetCore.Diagnostics.IExceptionHandlerFeature>()?.Error;
            if (ex is not null)
            {
                ctx.ProblemDetails.Detail = ex.Message;
                ctx.ProblemDetails.Extensions["exception"] = ex.GetType().FullName;
                ctx.ProblemDetails.Extensions["stackTrace"] = ex.StackTrace;
            }
        }
    };
});

// ── An unresolved tenant is not a server fault ─────────────────────────────
// UseExceptionHandler() below consults the IExceptionHandler chain before falling back to the
// default ProblemDetails response. This one recognises exactly one exception —
// TenantNotResolvedException, thrown by ICurrentTenantService.OrganisationId — and answers it
// 503 + Retry-After instead of the 500 an unmapped exception gets. A brand-new organisation's
// first page load hits it: Clerk mints the session token before the organisation claim is
// attached, so a real signed-in user momentarily belongs to no organisation we can see.
//
// Mapped centrally, here, rather than per controller: every tenant-scoped endpoint reads
// OrganisationId, so there is no controller that could opt out of this and stay correct.
// The rejected alternatives (401 signs the user out, 403 claims a permanent refusal) are
// argued in the handler's own summary.
builder.Services.AddExceptionHandler<TenantNotResolvedExceptionHandler>();

// ── CORS — Next.js frontend ────────────────────────────────────────────────
// Frontend:Url can be a single URL or a comma-separated EXACT list, e.g.
//   Frontend:Url=https://proculink.eu,https://www.proculink.eu
//
// SECURITY (P1-4): we intentionally DO NOT call
// SetIsOriginAllowedToAllowWildcardSubdomains(). Combining a wildcard-subdomain
// match with AllowCredentials() is dangerous — a future `https://*.vercel.app`
// (or any wildcard) entry in Frontend:Url would let ANY subdomain of that
// domain make CREDENTIALED cross-origin requests. Prod Frontend:Url is the
// exact two-origin list above (no wildcard), so requiring an exact origin
// match does not break prod and removes the credentialed-wildcard footgun.
builder.Services.AddCors(options =>
{
    var defaultOrigins = new List<string>
    {
        "http://localhost:3000",   // Next.js default dev port
        "http://localhost:8082",   // ProcuLink frontend dev port (package.json)
    };

    var configured = (builder.Configuration["Frontend:Url"] ?? string.Empty)
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    var allOrigins = defaultOrigins
        .Concat(configured)
        .Where(u => !string.IsNullOrWhiteSpace(u))
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToArray();

    options.AddPolicy("AllowFrontend", policy =>
        policy.WithOrigins(allOrigins)   // EXACT origins only — no wildcard subdomains
              .AllowAnyHeader()
              .AllowAnyMethod()
              // AllowAnyHeader governs the REQUEST headers a browser may send. It says
              // nothing about which RESPONSE headers script may read: that is the
              // exposed list, and without it a cross-origin fetch sees only the CORS-
              // safelisted ones. Retry-After is not safelisted, so the frontend — a
              // different origin from this API in every deployed environment — could
              // not read the wait on a 429 even once we started sending it. The 429
              // body carries retryAfterSeconds too, so a client that cannot read
              // headers still gets the number.
              //
              // Content-Disposition is exposed for the same reason. GET
              // /api/documents/{id}/source streams the original document and names it in that
              // header, but the frontend is a different origin and reaches the endpoint by
              // authenticated fetch (a bare <iframe src> cannot carry the bearer token), so
              // without this the one consumer the header exists for cannot read it.
              //
              // The paging headers are exposed for the third time for the same reason. GET
              // /api/exceptions keeps a bare JSON array as its body so its existing caller does
              // not break, which leaves X-Total-Count as the only place the row count can ride —
              // and a header a cross-origin pager cannot read is a total that does not exist.
              .WithExposedHeaders(
                  ["Retry-After", "Content-Disposition", .. ProcuLink.Api.Contracts.PaginationHeaders.All])
              .AllowCredentials());
});

// ── File storage ───────────────────────────────────────────────────────────
// Use LocalFileStorageService in dev when R2 credentials are absent.
// Set Storage:R2AccessKeyId in user-secrets or environment to switch to R2.
if (string.IsNullOrEmpty(builder.Configuration["Storage:R2AccessKeyId"]))
    builder.Services.AddSingleton<IFileStorageService, LocalFileStorageService>();
else
    builder.Services.AddSingleton<IFileStorageService, R2StorageService>();

// ── Domain services ────────────────────────────────────────────────────────
builder.Services.AddScoped<IOrderExceptionService, OrderExceptionService>();
// Task 8 (credential AAD binding) — idempotent boot backfill that re-encrypts pre-binding
// (version-1) credential blobs into the bound (version-2) envelope. See
// ICredentialBindingBackfillService for the columns covered and the delivery-credentials exclusion.
builder.Services.AddScoped<ICredentialBindingBackfillService, CredentialBindingBackfillService>();
// The read-only order archive (the three GETs on OrdersController).
builder.Services.AddScoped<IOrderQueryService, OrderQueryService>();
builder.Services.AddScoped<IBillingService, StripeBillingService>();
// Parity with the Worker (which runs the daily reconciliation sweep); keeps Development DI
// validation consistent across both hosts even though only the Worker executes the job.
builder.Services.AddScoped<IBillingReconciliationService, StripeSubscriptionReconciliationService>();

// ── Email API (Postmark over HTTPS) ──────────────────────────────────────
// Sends mail via a managed HTTP API (port 443), so it works on hosts that block outbound SMTP
// (e.g. Railway blocks 25/465/587). Registered ALWAYS so EmailApiDeliveryDispatcher can resolve
// it; IsConfigured=false (no token) → safe no-op. Backs both the support form and email delivery.
builder.Services.AddHttpClient(ProcuLink.Infrastructure.Services.Email.PostmarkEmailApiClient.HttpClientName, c =>
{
    c.Timeout = TimeSpan.FromSeconds(30);
});
builder.Services.AddScoped<IEmailApiClient, PostmarkEmailApiClient>();

// ── Support contact (Group L Wave 3) ─────────────────────────────────────
// Prefer the HTTP email API (Postmark). Fall back to legacy SMTP only for self-hosted deploys
// that set Smtp:Host; otherwise ConsoleEmailSender logs the email (no-op). Either way the support
// endpoint always 200s.
if (!string.IsNullOrWhiteSpace(builder.Configuration["Email:Postmark:ServerToken"]))
    builder.Services.AddScoped<IEmailSender, PostmarkEmailSender>();
else if (!string.IsNullOrWhiteSpace(builder.Configuration["Smtp:Host"]))
    builder.Services.AddScoped<IEmailSender, MailKitEmailSender>();
else
    builder.Services.AddScoped<IEmailSender, ConsoleEmailSender>();

builder.Services.AddScoped<ISupportContactService, SupportContactService>();

// ── Starter PO mapping templates — static, read-only, cached ─────────────

// ── Analytics (PostHog) — no-op when key absent ──────────────────────────
builder.Services.Configure<PostHogOptions>(builder.Configuration.GetSection("Analytics:PostHog"));
builder.Services.Configure<ProcuLink.Api.Services.Documents.DocumentEngineOptions>(builder.Configuration.GetSection("DocumentEngine"));
builder.Services.AddSingleton<ProcuLink.Api.Services.Documents.DocumentEngineGate>();
// Google Drive / Sheets destinations (plan 9b). Blank Google config = feature invisible. Both hosts
// register it: the Worker refreshes tokens during delivery.
builder.Services.Configure<ProcuLink.Infrastructure.Services.Google.GoogleOptions>(builder.Configuration.GetSection(ProcuLink.Infrastructure.Services.Google.GoogleOptions.Section));
builder.Services.AddHttpClient(ProcuLink.Infrastructure.Services.Google.GoogleOAuthClient.HttpClientName, c => c.Timeout = TimeSpan.FromSeconds(30)); // fixed Google hosts: no OutboundRequestGuard
builder.Services.AddScoped<ProcuLink.Core.Services.Google.ILinkedAccountOAuth, ProcuLink.Infrastructure.Services.Google.GoogleOAuthClient>();
// Microsoft accounts (plan 30). Blank Microsoft config = feature invisible. One app, one provider key per consent: outlook (mail), microsoft (files).
builder.Services.Configure<ProcuLink.Infrastructure.Services.Microsoft.MicrosoftOptions>(builder.Configuration.GetSection(ProcuLink.Infrastructure.Services.Microsoft.MicrosoftOptions.Section));
builder.Services.AddHttpClient(ProcuLink.Infrastructure.Services.Microsoft.MicrosoftOAuthClient.HttpClientName, c => c.Timeout = TimeSpan.FromSeconds(30)).RemoveAllLoggers(); // fixed Microsoft hosts: no OutboundRequestGuard. No request logging: a /shares URI carries the pasted sharing link
builder.Services.AddScoped<ProcuLink.Core.Services.Google.ILinkedAccountOAuth>(sp => new ProcuLink.Infrastructure.Services.Microsoft.MicrosoftOAuthClient(
    ProcuLink.Infrastructure.Services.Microsoft.MicrosoftProfile.Mailbox, sp.GetRequiredService<IHttpClientFactory>(),
    sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<ProcuLink.Infrastructure.Services.Microsoft.MicrosoftOptions>>()));
builder.Services.AddScoped<ProcuLink.Core.Services.Google.ILinkedAccountOAuth>(sp => new ProcuLink.Infrastructure.Services.Microsoft.MicrosoftOAuthClient( // microsoft (OneDrive files)
    ProcuLink.Infrastructure.Services.Microsoft.MicrosoftProfile.Files, sp.GetRequiredService<IHttpClientFactory>(),
    sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<ProcuLink.Infrastructure.Services.Microsoft.MicrosoftOptions>>()));
builder.Services.AddScoped<ProcuLink.Core.Services.Microsoft.IMicrosoftDriveLinks, ProcuLink.Infrastructure.Services.Microsoft.MicrosoftDriveLinks>();
builder.Services.AddScoped<ProcuLink.Api.Services.Google.LinkedAccountAvailability>();
builder.Services.AddScoped<ProcuLink.Core.Services.Google.ILinkedAccountTokens, ProcuLink.Infrastructure.Services.Google.LinkedAccountTokens>();
builder.Services.AddScoped<ProcuLink.Api.Services.Google.GoogleConnectService>(); // Api only: the Worker never connects
builder.Services.Configure<ProcuLink.Api.Services.Documents.ValidatorOptions>(builder.Configuration.GetSection("Validator"));
builder.Services.AddHttpClient(ProcuLink.Api.Services.Documents.PhormValidator.HttpClientName, c => c.Timeout = TimeSpan.FromSeconds(4)); // under the web app's 8 s budget; the Worker keeps 10 s
builder.Services.AddScoped<ProcuLink.Core.Documents.IStandardValidator, ProcuLink.Api.Services.Documents.PhormValidator>();
builder.Services.Configure<ProcuLink.Api.Services.Documents.PeppolLookupOptions>(builder.Configuration.GetSection("Peppol:Lookup"));
builder.Services.AddSingleton<ProcuLink.Api.Services.Documents.IPeppolSmpLocator, ProcuLink.Api.Services.Documents.DnsSmpLocator>();
builder.Services.AddSingleton<ProcuLink.Api.Services.Documents.PeppolReceiverLookup>();
builder.Services.AddScoped<ProcuLink.Api.Services.Documents.DocumentRechecker>();
builder.Services.AddScoped<ProcuLink.Api.Services.Documents.DocumentSender>();
builder.Services.AddScoped<ProcuLink.Api.Services.Documents.LookupSuggester>();
builder.Services.AddScoped<ProcuLink.Api.Services.Documents.DocumentIntakeService>();
builder.Services.AddScoped<ProcuLink.Core.Documents.IFlowDocumentSubmitter>(sp => sp.GetRequiredService<ProcuLink.Api.Services.Documents.DocumentIntakeService>());
builder.Services.AddScoped<ProcuLink.Core.Services.Delivery.IFlowDeliveryBounceHandler, ProcuLink.Api.Services.Documents.FlowDeliveryBounceHandler>();

// -- Flow intake pickups: SFTP / FTP / FTPS (more kinds register here) --
builder.Services.AddSingleton<ProcuLink.Api.Services.Documents.Intake.IPickupSource, ProcuLink.Api.Services.Documents.Intake.SftpPickupSource>();
builder.Services.AddSingleton<ProcuLink.Api.Services.Documents.Intake.IPickupSource>(sp => new ProcuLink.Api.Services.Documents.Intake.FtpPickupSource(
    ProcuLink.Core.Documents.IntakeKind.Ftp, sp.GetRequiredService<ProcuLink.Infrastructure.Services.Ingress.IFtpFetchClientFactory>(), sp.GetRequiredService<ProcuLink.Infrastructure.Services.Security.OutboundRequestGuard>()));
builder.Services.AddSingleton<ProcuLink.Api.Services.Documents.Intake.IPickupSource>(sp => new ProcuLink.Api.Services.Documents.Intake.FtpPickupSource(
    ProcuLink.Core.Documents.IntakeKind.Ftps, sp.GetRequiredService<ProcuLink.Infrastructure.Services.Ingress.IFtpFetchClientFactory>(), sp.GetRequiredService<ProcuLink.Infrastructure.Services.Security.OutboundRequestGuard>()));
builder.Services.AddSingleton<ProcuLink.Api.Services.Documents.Intake.IPickupSource>(sp => new ProcuLink.Api.Services.Documents.Intake.S3PickupSource(
    sp.GetRequiredService<IAmazonS3ClientFactory>(), sp.GetRequiredService<ProcuLink.Infrastructure.Services.Security.OutboundRequestGuard>()));
builder.Services.AddSingleton<ProcuLink.Api.Services.Documents.Intake.IPickupSource>(sp => new ProcuLink.Api.Services.Documents.Intake.ImapPickupSource(
    sp.GetRequiredService<ProcuLink.Infrastructure.Services.Security.OutboundRequestGuard>(),
    sp.GetRequiredService<ProcuLink.Api.Services.Documents.DocumentEngineGate>()));
// Scoped, unlike the others: it reads the scoped token store. The pickup jobs resolve sources per Hangfire scope.
builder.Services.AddScoped<ProcuLink.Api.Services.Documents.Intake.IPickupSource, ProcuLink.Api.Services.Documents.Intake.OutlookPickupSource>();
builder.Services.AddScoped<ProcuLink.Api.Jobs.FlowPickupJob>();
builder.Services.AddScoped<ProcuLink.Api.Jobs.FlowWebhookJob>();
builder.Services.AddScoped<ProcuLink.Api.Jobs.FlowPickupDispatchJob>();
builder.Services.AddScoped<ProcuLink.Api.Services.Documents.FlowDestinationService>();
builder.Services.AddScoped<ProcuLink.Api.Services.Documents.FlowIntakeService>();
builder.Services.AddSingleton<IAnalyticsService, PostHogAnalyticsService>();
builder.Services.AddScoped<ProcuLink.Core.Services.Organisation.IOrganisationSettingsService, ProcuLink.Infrastructure.Services.OrganisationSettingsService>();
builder.Services.AddSingleton<IAiMappingService, OpenAiMappingService>();
builder.Services.AddSingleton<ProcuLink.Core.Documents.IOutputDesigner, ProcuLink.Infrastructure.Services.Ai.OpenAiOutputDesigner>();
builder.Services.AddScoped<IAiUsageTracker, AiUsageTracker>();
builder.Services.AddScoped<IInboundAddressService, InboundAddressService>();
builder.Services.AddScoped<IInboundEmailRouter, InboundEmailRouter>();
// Outbound direction of the same provider relationship: Postmark's bounce / spam-complaint
// webhook. Without it a mistyped supplier address leaves the order reading 'delivered' forever.
builder.Services.AddScoped<IDeliveryBounceHandler, ProcuLink.Infrastructure.Services.Delivery.DeliveryBounceHandler>();

// ── Wave 2: pull-ingress (SFTP / S3-R2) + OCR fallback ────────────────────
builder.Services.AddSingleton<ISftpClientFactory, RenciSftpClientFactory>();
builder.Services.AddSingleton<IAmazonS3ClientFactory, AmazonS3ClientFactory>();

// ── FTP/FTPS fetch seam for the flow pickups (FtpPickupSource) ─────────────
// FluentFTP fetch seam is hardened (PASVEX + mandatory FTPS data encryption + 30 s
// timeouts) inside the factory.
builder.Services.AddSingleton<ProcuLink.Infrastructure.Services.Ingress.IFtpFetchClientFactory,
                              ProcuLink.Infrastructure.Services.Ingress.FluentFtpFetchClientFactory>();

// PDF rasterizer for the vision fallback (scanned/no-text PDFs). Self-contained
// PDFium + SkiaSharp natives — no extra system packages on the Debian base.
builder.Services.AddSingleton<IPdfRasterizer, SkiaPdfRasterizer>();
builder.Services.AddSingleton<IDocumentReader, OpenAiDocumentReader>();
// OCR seam. Opt-in self-hosted no-egress engine (RapidOcrNet) only when enabled —
// otherwise a no-op, so the ~12MB models + ONNX session are never loaded.
if (builder.Configuration.GetValue<bool>("NoEgressOcr:Enabled"))
    builder.Services.AddSingleton<IDocumentOcrService, RapidOcrDocumentOcrService>();
else
    builder.Services.AddSingleton<IDocumentOcrService, NoOpOcrService>();
// ── Wave 4: API keys ──────────────────────────
builder.Services.AddScoped<IApiKeyService, ApiKeyService>();
builder.Services.AddSingleton<DeliveryEncryptionService>();
builder.Services.AddSingleton<OutboundRequestGuard>();
// Group O reliability: retry-queue backoff + SLA window tunables (section Delivery:Reliability).
builder.Services.AddSingleton(sp =>
{
    var opts = new ProcuLink.Core.Services.Delivery.DeliveryReliabilityOptions();
    builder.Configuration
        .GetSection(ProcuLink.Core.Services.Delivery.DeliveryReliabilityOptions.SectionName)
        .Bind(opts);
    return opts;
});
builder.Services.AddScoped<IErpConnector, ErplyConnector>();
builder.Services.AddScoped<IErpConnector, DirectoConnector>();
builder.Services.AddScoped<IDeliveryDispatcher, HttpDeliveryDispatcher>();
builder.Services.AddScoped<IDeliveryDispatcher, SftpDeliveryDispatcher>();
builder.Services.AddScoped<IDeliveryDispatcher, FtpsDeliveryDispatcher>();
builder.Services.AddScoped<IDeliveryDispatcher, S3DeliveryDispatcher>();
builder.Services.AddScoped<IDeliveryDispatcher, GoogleDriveDeliveryDispatcher>();
builder.Services.AddScoped<IDeliveryDispatcher, GoogleSheetsDeliveryDispatcher>();
// Plan 33: KSeF. Fixed official hosts per environment (no OutboundRequestGuard), and no request logging: bodies carry the encrypted token.
builder.Services.Configure<ProcuLink.Infrastructure.Services.Ksef.KsefOptions>(builder.Configuration.GetSection(ProcuLink.Infrastructure.Services.Ksef.KsefOptions.Section));
builder.Services.AddHttpClient(ProcuLink.Infrastructure.Services.Ksef.KsefOptions.HttpClientName, c => c.Timeout = TimeSpan.FromSeconds(30)).RemoveAllLoggers();
builder.Services.AddScoped<ProcuLink.Infrastructure.Services.Ksef.KsefClient>();
builder.Services.AddScoped<IDeliveryDispatcher, KsefDeliveryDispatcher>();
builder.Services.AddScoped<IDeliveryDispatcher, B2BrouterDeliveryDispatcher>();
builder.Services.AddScoped<IDeliveryDispatcher, OneDriveDeliveryDispatcher>();
// Email delivery via HTTP email API (Postmark) — works where outbound SMTP is blocked.
builder.Services.AddScoped<IDeliveryDispatcher, EmailApiDeliveryDispatcher>();
// Legacy raw-SMTP dispatcher: RETIRED from offered channels (blocked on the cloud host). Registered
// only when a self-hosted operator opts in via Delivery:EnableSmtp=true (default off).
if (builder.Configuration.GetValue<bool>("Delivery:EnableSmtp"))
    builder.Services.AddScoped<IDeliveryDispatcher, SmtpDeliveryDispatcher>();
builder.Services.AddScoped<IDeliveryDispatcher, ErplyDeliveryDispatcher>();
builder.Services.AddScoped<IDeliveryDispatcher, DirectoDeliveryDispatcher>();

// GDPR per-order erasure (admin-triggered): deletes the R2 blobs + every order-tied DB row.
builder.Services.AddScoped<IDataErasureService, ProcuLink.Infrastructure.Services.DataErasureService>();
// Whole-organisation erase (admin endpoint + Worker DisposableOrgSweepJob); receipt in platform_audit_events.
builder.Services.AddScoped<IOrganisationEraser, ProcuLink.Infrastructure.Services.OrganisationEraser>();
// An erase on request then removes the workspace's sign-in accounts at Clerk. The Worker registers no
// remover: the sweep never asks for that step.
builder.Services.AddHttpClient("clerk", c => { c.BaseAddress = new Uri("https://api.clerk.com/v1/"); c.Timeout = TimeSpan.FromSeconds(30); });
builder.Services.AddScoped<ISignInAccountRemover, ProcuLink.Api.Services.ClerkAccountRemover>();
// Particular documents of one workspace, on a written request; receipt in platform_audit_events.
builder.Services.AddScoped<IDocumentEraser, ProcuLink.Infrastructure.Services.DocumentEraser>();

// SourceMap engine tokenizer: extracts every addressable value from a source file (CSV + XML concrete;
// other formats return an empty list). Singleton — stateless, reused across requests.
builder.Services.AddSingleton<ProcuLink.Transform.Tokenizing.ISourceTokenizer, ProcuLink.Transform.Tokenizing.SourceTokenizer>();

// ── Health checks (G5) — liveness vs readiness ────────────────────────────
// Liveness (/health) is a fast, dependency-free 200 served by HealthController
// so Railway's container probe never gets killed by a transient DB/R2 blip.
// Readiness (/health/ready, mapped below) runs the dependency checks tagged
// "ready": DB reachability, storage reachability, and the background-migration
// readiness flag. Railway/monitoring can probe readiness to see degraded state
// (e.g. migrations failed) without the process going down (liveness stays up).
builder.Services.AddHealthChecks()
    // DB reachable — opens a connection (CanConnectAsync). Implemented with plain
    // EF Core (already referenced) rather than AddDbContextCheck, which would pull
    // in the extra HealthChecks.EntityFrameworkCore package.
    .AddCheck<ProcuLink.Api.Controllers.DatabaseHealthCheck>(
        name: "database",
        failureStatus: HealthStatus.Unhealthy,
        tags: new[] { "ready" })
    // R2 / local storage reachable (degrades gracefully when R2 isn't configured).
    .AddCheck<ProcuLink.Api.Controllers.StorageHealthCheck>(
        name: "storage",
        failureStatus: HealthStatus.Degraded,
        tags: new[] { "ready" })
    // Background auto-migration readiness — Unhealthy once all retries are exhausted.
    .AddCheck<ProcuLink.Api.Controllers.MigrationReadinessHealthCheck>(
        name: "migrations",
        failureStatus: HealthStatus.Unhealthy,
        tags: new[] { "ready" })
    // Worker (Hangfire server) heartbeat freshness — Degraded (keeps /health/ready
    // at HTTP 200) when no worker is registered or its heartbeat is stale. Reads the
    // SHARED Hangfire Postgres storage via IMonitoringApi (registered above) — no new
    // table/job. The structured JSON body carries workerHealthy:false so the external
    // uptime workflow + WorkerHealthAlertJob alert without the API self-evicting on a
    // Worker blip. See WorkerHeartbeatHealthCheck remarks for the severity rationale.
    .AddCheck<ProcuLink.Api.Controllers.WorkerHeartbeatHealthCheck>(
        name: "worker",
        failureStatus: HealthStatus.Degraded,
        tags: new[] { "ready" })
    // Recurring-job DISPATCHER liveness — Degraded when a watched sweep job's last execution is
    // stale or unreadable. The check above answers "is a Hangfire server registered and beating";
    // this one answers "are scheduled jobs actually firing", which the server heartbeat cannot,
    // because a wedged dispatcher or a saturated worker pool keeps beating while nothing runs.
    // Reads Hangfire's own recurring-job record from the SHARED storage — no new table or job.
    // Until now that failure was visible only to a human grepping the Worker logs for
    // WORKER-HEARTBEAT. Degraded (not Unhealthy) for the same reason as "worker": the API must not
    // evict itself over another process's fault.
    .AddCheck<ProcuLink.Api.Controllers.RecurringJobDispatcherHealthCheck>(
        name: "recurringJobs",
        failureStatus: HealthStatus.Degraded,
        tags: new[] { "ready" });

// IMonitoringApi is registered scoped (factory wrapper) above for OpsHealthService.
// The WorkerHeartbeatHealthCheck is resolved as a singleton by the health-check
// system, so it cannot take a scoped IMonitoringApi via the constructor — instead
// its ctor parameter is optional and it falls back to JobStorage.Current at probe
// time (which is the same singleton storage). No extra registration needed.

// ── OpenAPI — Swashbuckle for spec, Scalar for UI ──────────────────────────
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    options.SwaggerDoc("v1", new Microsoft.OpenApi.Models.OpenApiInfo
    {
        Title = "ProcuLink API",
        Version = "v1",
        Description = "Purchase Order processing API"
    });
    options.AddSecurityDefinition("Bearer", new Microsoft.OpenApi.Models.OpenApiSecurityScheme
    {
        Name = "Authorization",
        Type = Microsoft.OpenApi.Models.SecuritySchemeType.Http,
        Scheme = "bearer",
        BearerFormat = "JWT",
        In = Microsoft.OpenApi.Models.ParameterLocation.Header,
        Description = "Paste a Clerk session JWT (without 'Bearer ' prefix)."
    });
    options.AddSecurityRequirement(new Microsoft.OpenApi.Models.OpenApiSecurityRequirement
    {
        {
            new Microsoft.OpenApi.Models.OpenApiSecurityScheme
            {
                Reference = new Microsoft.OpenApi.Models.OpenApiReference
                {
                    Type = Microsoft.OpenApi.Models.ReferenceType.SecurityScheme,
                    Id = "Bearer"
                }
            },
            Array.Empty<string>()
        }
    });
});

// ──────────────────────────────────────────────────────────────────────────
var app = builder.Build();
// ──────────────────────────────────────────────────────────────────────────

// ── Forwarded headers — FIRST middleware in the pipeline ─────────────────
// Must run before anything that reads Connection.RemoteIpAddress (the rate
// limiter's partition key, TenantResolutionMiddleware's trial-farming
// throttle) or Request.Scheme. Trust decision + ForwardLimit=1 rationale are
// documented at the ForwardedHeadersOptions registration above.
app.UseForwardedHeaders();

// Immediately after forwarded headers so it wraps everything below and the status
// code it reads is the one actually sent. Logs nothing unless a database fault was
// recorded during the request.
app.UseDatabaseFaultOutcome();

// ── Startup configuration validation ─────────────────────────────────────
// In Production any missing required key throws and lists every gap in one
// shot. In non-production environments missing keys log a warning instead so
// devs can still run the API without every secret wired up.
{
    var startupLogger = app.Services
        .GetRequiredService<ILoggerFactory>()
        .CreateLogger("ProcuLink.Startup");
    StartupConfigurationValidator.Validate(
        configuration:    app.Configuration,
        logger:           startupLogger,
        environmentName:  app.Environment.EnvironmentName,
        requiredKeys:     StartupConfigurationValidator.ApiRequiredKeys,
        optionalKeys:     StartupConfigurationValidator.OptionalKeys,
        componentName:    "ProcuLink.Api");
}

// ── Global exception handler (P1-2) ───────────────────────────────────────
// Installed EARLY — before routing/CORS/auth — so it wraps the entire request
// pipeline and converts any unhandled exception into an RFC-7807
// application/problem+json response (via AddProblemDetails above).
//
// Sentry still captures every exception: UseSentry() (configured on the WebHost
// at the very top) installs Sentry's middleware ahead of this one, so the throw
// propagates up through Sentry's scope BEFORE this handler turns it into a
// response — the handler does not swallow it from Sentry's perspective.
//
// No stack trace ever leaks in Production: UseExceptionHandler emits only the
// standard ProblemDetails fields (type/title/status). We attach developer
// exception details (the message + stack) ONLY in Development, surfaced as
// ProblemDetails extensions for local debugging.
app.UseExceptionHandler();

// ── Baseline security response headers (every API response) ───────────────
// nosniff stops content-type sniffing; HSTS instructs browsers that hit the API
// host directly to pin HTTPS (TLS is terminated at Railway, so we send the header
// rather than redirect). Referrer-Policy limits cross-origin referrer leakage.
// Set via OnStarting so they apply regardless of which middleware writes the body.
app.Use(async (context, next) =>
{
    context.Response.OnStarting(() =>
    {
        var headers = context.Response.Headers;
        headers["X-Content-Type-Options"] = "nosniff";
        headers["Strict-Transport-Security"] = "max-age=63072000; includeSubDomains";
        headers["Referrer-Policy"] = "strict-origin-when-cross-origin";
        return Task.CompletedTask;
    });
    await next();
});

// ── OpenAPI / Scalar UI — dev only ────────────────────────────────────────
if (app.Environment.IsDevelopment())
{
    // Swashbuckle generates the spec at /swagger/v1/swagger.json
    app.UseSwagger();

    // Scalar UI at /scalar — replaces Swagger UI
    app.MapScalarApiReference(options =>
    {
        options.WithTitle("ProcuLink API");
        options.WithOpenApiRoutePattern("/swagger/v1/swagger.json");
        options.WithDefaultHttpClient(ScalarTarget.CSharp, ScalarClient.HttpClient);
    });

    // Hangfire dashboard — local dev only; no auth guard needed in dev
    app.UseHangfireDashboard("/hangfire");
}

// HTTPS redirection is intentionally NOT enabled in any environment:
//  - Production: Railway terminates TLS at the load balancer; the container
//    only serves HTTP, so a 307 from the app makes the Railway health check fail.
//  - Development: the Next.js frontend (http://localhost:8082) calls the API at
//    http://localhost:5223 (NEXT_PUBLIC_API_BASE_URL). A dev http→https 307 to
//    https://localhost:7230 breaks the CORS *preflight* on the first cross-origin
//    call — browsers never follow redirects for an OPTIONS preflight — which
//    surfaced as "/orders/[id] → Order Not Found" on first navigation while the
//    same order loaded fine elsewhere. Both the HTTP and HTTPS Kestrel endpoints
//    are served directly (see Properties/launchSettings.json `https` profile:
//    "https://localhost:7230;http://localhost:5223"), so no redirect is needed.
// If you reintroduce HTTPS redirection it MUST sit after UseCors and must not
// apply to the frontend's HTTP origin, or first-call CORS will break again.
app.UseCors("AllowFrontend");

// Pipeline order: Authenticate → resolve tenant → rate-limit → Authorize → controllers
app.UseAuthentication();
app.UseMiddleware<TenantResolutionMiddleware>();
app.UseRateLimiter();
app.UseAuthorization();

app.MapControllers();
ProcuLink.Api.Mcp.McpSetup.MapProcuLinkMcp(app);

// Liveness (/health) is served by HealthController (fast, dependency-free 200) so
// Railway's container probe is never blocked by a slow dependency. Readiness
// (/health/ready) runs ONLY the "ready"-tagged checks — DB, storage, migration flag,
// worker heartbeat and recurring-job dispatch — and reports the aggregate status so
// monitoring can see degraded state without taking the process down.
//
// HTTP status: Healthy/Degraded → 200, Unhealthy → 503 (the default
// MapHealthChecks status-code map). A stale Worker is Degraded → 200, but the JSON
// body carries workerHealthy:false so the external uptime workflow alerts on it.
//
// BODY: a structured JSON payload (instead of the default plain "Healthy" string)
// with per-check status/description/duration + TWO flattened booleans the uptime
// workflow + dashboards read: workerHealthy and recurringJobsHealthy. workerHealthy is
// asserted directly by .github/workflows/uptime.yml, which fails the run on it being
// false; recurringJobsHealthy reaches the same workflow through the Degraded roll-up
// gate, which fails the run and names the degraded checks. Both render FALSE when
// their check entry is absent — a monitor that vanished is not evidence of health.
// ResponseWriter is the only customisation — it NEVER includes secrets (each check's
// Data bag is counts/ages/booleans/config KEY names only, never a config VALUE).
app.MapHealthChecks("/health/ready", new Microsoft.AspNetCore.Diagnostics.HealthChecks.HealthCheckOptions
{
    Predicate = check => check.Tags.Contains("ready"),
    ResponseWriter = ProcuLink.Api.Controllers.HealthResponseWriter.WriteReadinessJsonAsync,
});

// ── Auto-migrate after server starts ─────────────────────────
// Runs AFTER the HTTP server is listening so the Railway health check
// succeeds immediately. We use ApplicationStarted so the scope is created
// inside a running host, and Task.Run so the callback returns at once.
//
// The token is ApplicationStopping: the retry backoff must not keep a
// fire-and-forget task — and its eventual write to the process-global
// MigrationReadiness flag — alive after the host it belongs to is gone.
// See MigrationBootstrap for the loop, the fail-loud path, and the
// non-relational skip.
app.Lifetime.ApplicationStarted.Register(() =>
{
    _ = Task.Run(
        () => MigrationBootstrap.RunAsync(
            app.Services, app.Configuration, app.Lifetime.ApplicationStopping),
        CancellationToken.None);
});

// ── Analytics graceful flush on shutdown ─────────────────────────────────
app.Lifetime.ApplicationStopping.Register(() =>
{
    var svc = app.Services.GetRequiredService<IAnalyticsService>();
    try { svc.FlushAsync(default).GetAwaiter().GetResult(); } catch { /* swallow */ }
});

app.Run();
