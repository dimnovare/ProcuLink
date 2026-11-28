using System.Linq.Expressions;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using ProcuLink.Api.Services.Documents;
using ProcuLink.Core.Constants;
using ProcuLink.Core.Documents;
using ProcuLink.Core.Entities;
using ProcuLink.Core.Services;
using ProcuLink.Core.Services.Delivery;
using ProcuLink.Core.Services.Security;
using ProcuLink.Infrastructure;
using ProcuLink.Infrastructure.Services;
using ProcuLink.Infrastructure.Services.Delivery;

namespace ProcuLink.Api.Jobs;

/// <summary>
/// Hangfire job: delivers one queued flow delivery through its destination's dispatcher. Claim-first, so a duplicate
/// activation finds zero rows and does nothing. It schedules its own retries and dead-letters at the attempt cap.
/// A crash or a thrown cancellation leaves the row <c>delivering</c> until <see cref="ReclaimAfter"/> passes; then the next
/// activation (or the sweep) reclaims it, and dead-letters it instead of re-sending when the channel cannot de-duplicate.
/// </summary>
public class DeliverDocumentJob(
    ProcuLinkDbContext db, IFileStorageService storage, FlowDestinationService destinations,
    IEnumerable<IDeliveryDispatcher> dispatchers, IBackgroundJobClient jobs, DeliveryReliabilityOptions reliability,
    ILogger<DeliverDocumentJob> logger)
{
    public static readonly TimeSpan ReclaimAfter = TimeSpan.FromMinutes(2);

    public const string SendStoppedError = "Sending stopped before it finished. Open the document and send it again.";

    [Queue("critical")]
    [AutomaticRetry(Attempts = 0)]
    public async Task ExecuteAsync(Guid deliveryId, Guid organisationId, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var stale = now - ReclaimAfter;
        // A fresh claim (queued or failed) differs from a reclaim (a delivering row whose owner went quiet): a reclaim's outcome is unknown.
        var claimed = await ClaimAsync(deliveryId, organisationId, d => d.Status == FlowDeliveryStatus.Queued || (d.Status == FlowDeliveryStatus.Failed && (d.NextAttemptAt == null || d.NextAttemptAt <= now)), now, ct);
        var reclaimed = false;
        if (claimed == 0)
        {
            claimed = await ClaimAsync(deliveryId, organisationId, d => d.Status == FlowDeliveryStatus.Delivering && d.ClaimedAt < stale, now, ct);
            reclaimed = true;
        }
        if (claimed == 0) return;

        var delivery = await db.Set<FlowDelivery>().FirstAsync(d => d.Id == deliveryId && d.OrgId == organisationId, ct);
        var doc = await db.FlowDocuments.FirstAsync(d => d.Id == delivery.DocumentId && d.OrgId == organisationId, ct);
        var destination = delivery.DestinationId is { } destinationId
            ? await db.Set<FlowDestination>().FirstOrDefaultAsync(d => d.Id == destinationId && d.OrgId == organisationId, ct)
            : null;
        var dispatcher = destination is null
            ? null
            : dispatchers.FirstOrDefault(x => string.Equals(x.Protocol, destination.Protocol, StringComparison.OrdinalIgnoreCase));
        var flow = await db.Flows.Where(f => f.Id == doc.FlowId && f.OrgId == organisationId).Select(f => new { f.Name, f.FieldsJson }).FirstAsync(ct);
        // Only an email composes words around the file: its default message is in the document's language.
        var language = destination?.Protocol == DeliveryProtocolConstants.Email
            ? Transform.Documents.DocumentLanguage.Of(DocumentJson.Deserialize<ReadResult>(doc.ReadJson), DocumentJson.Deserialize<FlowFieldList>(flow.FieldsJson))
            : null;
        var config = destination is null ? null : FlowDestinationService.ToDeliveryConfig(destination, flow.Name, test: false, language);

        string? deadLetter = null, kind = null;
        var credentials = "";
        if (destination is null) (deadLetter, kind) = ("The destination was removed.", FlowDeliveryFailureKind.Setup);
        else if (dispatcher is null) deadLetter = "No dispatcher for this destination.";
        else if (destination.Protocol == DeliveryProtocolConstants.Ksef && FlowDestinationService.KsefEnvironment(destination) != delivery.RemoteEnvironment)
            // Queued for one KSeF environment (and confirmed for Production only there): never sent to another.
            (deadLetter, kind) = ("This KSeF destination was switched to another environment after this invoice was queued. Nothing was sent. Send the document again to check and confirm it.", FlowDeliveryFailureKind.Setup);
        else if (reclaimed && (dispatcher.ResendSafety == ResendSafety.Unsafe || DeliveryRepair.CannotRepairItsOwnFile(config!)))
            deadLetter = destination.Protocol == DeliveryProtocolConstants.Ksef
                ? "KSeF may have received the invoice, but we couldn't confirm the result. Check it in Aplikacja Podatnika KSeF before sending again; sending again may issue it twice."
                : "This may already have been sent. Check with the recipient before sending again.";
        else
            try { credentials = destinations.DecryptCredentials(destination); }
            catch (CredentialUnbindableException) { deadLetter = "Destination credentials could not be decrypted."; }

        DeliveryResult result;
        if (deadLetter is not null)
            (result, kind) = (new DeliveryResult(false, deadLetter, Outcome: DeliveryOutcome.NotRetryable), kind ?? FlowDeliveryFailureKind.Internal);
        else
            try
            {
                using var buffer = new MemoryStream();
                await using (var artifact = await storage.DownloadAsync(delivery.ArtifactKey!, ct)) await artifact.CopyToAsync(buffer, ct);
                result = await dispatcher!.DispatchAsync(
                    buffer.ToArray(), delivery.FileName, delivery.ContentType, config!, credentials, ct,
                    idempotencyKey: delivery.DispatchKey.ToString("N"), isTestFire: false);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // Dispatchers return failures rather than throw; a storage or SDK fault (even a timeout) is treated the same way.
                logger.LogError(ex, "DeliverDocumentJob could not dispatch delivery {DeliveryId}", deliveryId);
                (result, kind) = (new DeliveryResult(false, "The output could not be sent."), FlowDeliveryFailureKind.Internal);
            }

        if (destination is not null) FlowDestinationService.RecordLearnedHostKey(destination, result);

        // A receipt (a KSeF UPO) is stored before the transaction; failing to keep it never fails what was delivered.
        string? receiptKey = null;
        if (result is { Success: true, Receipt: { } receipt })
            try { receiptKey = await storage.UploadAsync(new MemoryStream(receipt, writable: false), $"{delivery.ArtifactKey}.upo.xml", "application/xml", CancellationToken.None); }
            catch (Exception) { logger.LogWarning("DeliverDocumentJob could not store the receipt of delivery {DeliveryId}", deliveryId); }

        // Sibling deliveries finish concurrently: take the document row's lock first so each roll-up sees the others' committed result.
        // The dispatch is done and its result known: a shutdown must not roll that back.
        var save = CancellationToken.None;
        await using var tx = await db.Database.BeginTransactionAsync(save);
        var finishedAt = DateTime.UtcNow;
        await db.FlowDocuments.Where(d => d.Id == doc.Id && d.OrgId == organisationId)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.UpdatedAt, finishedAt), save);

        delivery.UpdatedAt = finishedAt;
        delivery.ResponseCode = result.ResponseCode;
        delivery.NextAttemptAt = null;
        TimeSpan? retryIn = null;
        if (result.Success)
        {
            delivery.Status = FlowDeliveryStatus.Delivered;
            delivery.DeliveredAt = finishedAt;
            delivery.LastError = null;
            (delivery.RemoteReference, delivery.RemoteEnvironment, delivery.ReceiptKey) = (result.RemoteReference, result.RemoteEnvironment, receiptKey);
        }
        else
        {
            delivery.LastError = result.ErrorMessage;
            delivery.RemoteReference = result.RemoteReference ?? delivery.RemoteReference;   // what KSeF may already hold
            if (result.Outcome == DeliveryOutcome.NotRetryable || delivery.Attempts >= reliability.MaxAttempts)
                (delivery.Status, delivery.FailureKind) = (FlowDeliveryStatus.DeadLetter, kind ?? FlowDeliveryFailureKind.For(result, delivery.Protocol));
            else
            {
                retryIn = reliability.NextRetryDelay(delivery.Attempts, result.RetryAfter, Random.Shared.NextDouble());
                delivery.Status = FlowDeliveryStatus.Failed;
                delivery.NextAttemptAt = finishedAt + retryIn;
            }
        }

        var before = await RollUpAsync(db, doc, delivery, finishedAt, save, destination?.Name);
        await db.SaveChangesAsync(save);
        await tx.CommitAsync(save);

        if (delivery.Status == FlowDeliveryStatus.DeadLetter)
            LogDeadLetter(logger, delivery, deadLetter is not null ? "precheck" : result.Outcome == DeliveryOutcome.NotRetryable ? "refused" : "attempts_exhausted");
        if (retryIn is { } delay) Schedule(jobs, deliveryId, organisationId, delay);
        else await AnnounceAsync(db, jobs, doc, before, logger, save);
    }

    private Task<int> ClaimAsync(Guid deliveryId, Guid orgId, Expression<Func<FlowDelivery, bool>> eligible, DateTime now, CancellationToken ct) =>
        db.Set<FlowDelivery>().Where(d => d.Id == deliveryId && d.OrgId == orgId).Where(eligible)
            .ExecuteUpdateAsync(s => s
                .SetProperty(d => d.Status, FlowDeliveryStatus.Delivering)
                .SetProperty(d => d.ClaimedAt, now)
                .SetProperty(d => d.Attempts, d => d.Attempts + 1)
                .SetProperty(d => d.UpdatedAt, now), ct);

    /// <summary>
    /// A KSeF or B2Brouter dead letter that kept a reference: the network holds the invoice (a duplicate, or one it refused) or may (an unconfirmed outcome). Or a
    /// B2Brouter file refusal (400/406/422: a seller not on the account, a number already taken): the file is wrong, not the destination. Fixing the destination is
    /// the wrong advice for either, so it names no destination to fix.
    /// </summary>
    public static bool RemoteMayHold(string protocol, string status, string? remoteReference, int? responseCode) =>
        status == FlowDeliveryStatus.DeadLetter && (protocol is DeliveryProtocolConstants.Ksef or DeliveryProtocolConstants.B2Brouter && remoteReference != null
            || protocol == DeliveryProtocolConstants.B2Brouter && responseCode is 400 or 406 or 422);

    public static void Enqueue(IBackgroundJobClient jobs, Guid deliveryId, Guid organisationId) =>
        jobs.Enqueue<DeliverDocumentJob>(j => j.ExecuteAsync(deliveryId, organisationId, CancellationToken.None));

    public static void Schedule(IBackgroundJobClient jobs, Guid deliveryId, Guid organisationId, TimeSpan delay) =>
        jobs.Schedule<DeliverDocumentJob>(j => j.ExecuteAsync(deliveryId, organisationId, CancellationToken.None), delay);

    /// <summary>
    /// Sets the document's status from its counted deliveries (<paramref name="finished"/>, when given, replaces its stored row) and writes the delivered / delivery_failed
    /// audit row for it. With no finished delivery (the sweep's repair) the row is written only when the document ends up <c>send_failed</c>. Call before save (inside the
    /// caller's transaction when it holds the document lock); <paramref name="destinationName"/> is kept in the event so it survives a rename or delete; returns the status the document had before.
    /// </summary>
    public static async Task<string> RollUpAsync(ProcuLinkDbContext db, FlowDocument doc, FlowDelivery? finished, DateTime at, CancellationToken ct, string? destinationName = null)
    {
        var before = doc.Status;
        var siblings = await db.Set<FlowDelivery>().Where(d => d.OrgId == doc.OrgId && d.DocumentId == doc.Id && (finished == null || d.Id != finished.Id)).ToListAsync(ct);
        if (finished is not null) siblings.Add(finished);
        doc.Status = FlowDeliveryStatus.DocumentStatusFor(siblings.Where(d => FlowDeliveryStatus.CountsTowardDocument(d.OutputId, d.Status)).Select(d => d.Status));
        doc.UpdatedAt = at;
        var delivered = finished?.Status == FlowDeliveryStatus.Delivered;
        if (finished is null ? doc.Status == DocumentStatus.SendFailed : finished.Status is FlowDeliveryStatus.Delivered or FlowDeliveryStatus.DeadLetter)
            DocumentAudit.Add(db, doc, delivered ? "document.delivered" : "document.delivery_failed",
                new { output = finished?.OutputName, protocol = finished?.Protocol, responseCode = finished?.ResponseCode, error = finished is null ? SendStoppedError : finished.LastError,
                    attempts = finished?.Attempts, destinationId = finished is not null && RemoteMayHold(finished.Protocol, finished.Status, finished.RemoteReference, finished.ResponseCode) ? null : finished?.DestinationId, file = finished?.FileName, destination = destinationName, version = doc.FlowVersion }, null);
        return before;
    }

    /// <summary>Call after commit: enqueues the document's sent / send_failed webhook only when the roll-up moved it to one of those statuses.</summary>
    public static Task AnnounceAsync(ProcuLinkDbContext db, IBackgroundJobClient jobs, FlowDocument doc, string before, ILogger logger, CancellationToken ct)
    {
        if (doc.Status is not (DocumentStatus.Sent or DocumentStatus.SendFailed) || doc.Status == before) return Task.CompletedTask;
        if (doc.Status == DocumentStatus.Sent) DocumentRechecker.EnqueueSameSender(jobs, doc);
        return FlowWebhook.EnqueueAsync(db, jobs, doc, doc.Status == DocumentStatus.Sent ? FlowWebhookEvent.Sent : FlowWebhookEvent.SendFailed, logger, ct);
    }

    public static void LogDeadLetter(ILogger logger, FlowDelivery delivery, string reasonClass) =>
        logger.LogWarning("Flow delivery {DeliveryId} (org {OrgId}, {Protocol}) dead-lettered: {ReasonClass}.", delivery.Id, delivery.OrgId, delivery.Protocol, reasonClass);
}
