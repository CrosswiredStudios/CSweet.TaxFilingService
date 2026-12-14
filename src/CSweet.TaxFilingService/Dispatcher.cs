using System.Threading.Channels;
using CSweet.TaxFiling.Contracts;

namespace CSweet.TaxFilingService;

// There is no production wire payload in this protocol. Only a numeric
// packet digest can reach the simulated authority.
internal interface ISimulationAuthority
{
    Task SubmitAsync(Guid id, string digest, CancellationToken ct);
    Task<string?> LookupAsync(Guid id, string digest, CancellationToken ct);
}

internal sealed class LocalAuthority(Ledger ledger, IConfiguration config) : ISimulationAuthority
{
    public Task SubmitAsync(Guid id, string digest, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var decision = config.GetValue<bool>("Filing:SimulateRejection") ? "SIM_REJECTED" : "SIM_ACCEPTED";
        ledger.Run(tx => { tx.Simulate(id, digest, decision); return true; });
        return Task.CompletedTask;
    }
    public Task<string?> LookupAsync(Guid id, string digest, CancellationToken ct) =>
        Task.FromResult(ledger.Run(tx => tx.Lookup(id, digest), readOnly: true));
}

internal sealed class Wake
{
    private readonly Channel<bool> channel = Channel.CreateBounded<bool>(1);
    public void Signal() => channel.Writer.TryWrite(true);
    public async Task WaitAsync(CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(3));
        try { await channel.Reader.ReadAsync(deadline.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
    }
}

internal sealed class Dispatcher(Ledger ledger, ISimulationAuthority authority, TimeProvider clock)
{
    // A human can ask about a late acknowledgment after automatic retries end.
    // Neither a negative lookup nor a repeated request releases the filing slot.
    internal async Task<Receipt> ReconcileAsync(Caller caller, Guid id, CancellationToken ct)
    {
        if (caller.Role != Protocol.Filer) throw new FilingError(403, "role_denied");
        var entry = ledger.Run(tx => tx.ById(caller.Account, id), readOnly: true);
        var r = entry.Receipt;
        if (r.Phase is Phase.SimulatedAccepted or Phase.SimulatedRejected) return r;
        if (r.Phase != Phase.NeedsReview) throw new FilingError(409, "reconciliation_not_due");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var result = await authority.LookupAsync(id, r.Digest, timeout.Token);
        if (result is not ("SIM_ACCEPTED" or "SIM_REJECTED")) return r;
        return ledger.Run(tx =>
        {
            var current = tx.ById(caller.Account, id);
            if (current.Receipt.Phase != Phase.NeedsReview) return current.Receipt;
            return tx.Save(current with { Receipt = FinalizeReceipt(r, result == "SIM_ACCEPTED"
                ? Phase.SimulatedAccepted : Phase.SimulatedRejected) });
        });
    }

    private static Receipt FinalizeReceipt(Receipt receipt, Phase phase) => receipt with
    {
        Phase = phase,
        SimulationReference = phase is Phase.SimulatedAccepted or Phase.SimulatedRejected ? $"SIM-{receipt.Id:N}" : null,
        Reason = phase switch
        {
            Phase.SimulatedRejected => "synthetic_correction_required",
            Phase.NeedsReview => "verify_outcome",
            _ => null
        }
    };

    // A crash after the durable send claim always resumes with a lookup.
    // A missing reply never grants permission for a second send.
    internal async Task<bool> DispatchOneAsync(CancellationToken ct)
    {
        bool processed = false, send = false;
        Entry? job = ledger.Run<Entry?>(tx =>
        {
            var now = clock.GetUtcNow();
            if (tx.Due(now) is not { } entry) return null;
            processed = true;
            var r = SubmissionFlow.Expire(tx, entry, now);
            if (r.Phase == Phase.Expired) return null;
            if (r.Phase is not (Phase.Queued or Phase.Sending or Phase.Reconciling) ||
                r.RequiredApprovals.Length == 0 || !r.RequiredApprovals.All(r.Approved.Contains) || entry.Attempts >= 5)
            {
                tx.Save(entry with { Due = null, Lease = null, Receipt = r with { Phase = Phase.NeedsReview, Reason = "verify_outcome" } });
                return null;
            }
            send = r.Phase == Phase.Queued;
            var claimed = entry with
            {
                Lease = Guid.NewGuid(), Attempts = entry.Attempts + 1, Due = now.AddSeconds(30),
                Receipt = r with { Phase = send ? Phase.Sending : Phase.Reconciling }
            };
            tx.Save(claimed);
            return claimed;
        });
        if (job == null) return processed;

        string? outcome = null;
        var receipt = job.Receipt;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            if (send) await authority.SubmitAsync(receipt.Id, receipt.Digest, timeout.Token);
            outcome = await authority.LookupAsync(receipt.Id, receipt.Digest, timeout.Token);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is TimeoutException or IOException or OperationCanceledException)
        {
            // Keep the identity, reconcile on the next due date.
        }
        ledger.Run(tx =>
        {
            var current = tx.ById(job.Account, receipt.Id);
            if (current.Lease != job.Lease) return false;
            var phase = outcome switch
            {
                "SIM_ACCEPTED" => Phase.SimulatedAccepted,
                "SIM_REJECTED" => Phase.SimulatedRejected,
                _ => job.Attempts >= 5 ? Phase.NeedsReview : Phase.Reconciling
            };
            tx.Save(job with
            {
                Lease = null,
                Due = phase == Phase.Reconciling ? clock.GetUtcNow().AddSeconds(1 << job.Attempts) : null,
                Receipt = FinalizeReceipt(receipt, phase)
            });
            return true;
        });
        return true;
    }
}

internal sealed class Pump(Dispatcher dispatcher, Wake wake, ILogger<Pump> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                for (int i = 0; i < 32 && !stoppingToken.IsCancellationRequested; i++)
                {
                    if (!await dispatcher.DispatchOneAsync(stoppingToken)) break;
                    if (i == 31) wake.Signal();
                }
            }
            catch (Exception e) when (!stoppingToken.IsCancellationRequested)
            {
                log.LogError("Simulation dispatch interrupted ({Category}). Recovering from ledger.", e.GetType().Name);
            }
            await wake.WaitAsync(stoppingToken);
        }
    }
}
