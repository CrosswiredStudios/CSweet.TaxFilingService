using CSweet.TaxEngine;
using CSweet.TaxFiling.Contracts;

namespace CSweet.TaxFilingService;

internal sealed class SubmissionFlow(Ledger ledger, Credentials identities, TimeProvider clock, Wake wake)
{
    private static void Allow(bool ok)
    {
        if (!ok) throw new FilingError(403, "role_denied");
    }

    public Receipt Stage(Caller caller, StageRequest request)
    {
        Allow(caller.Role == Protocol.Stager);
        if (!request.Synthetic || request.RequestId == Guid.Empty || request.CaseId == Guid.Empty)
            throw new FilingError(400, "synthetic_case_required");
        var draft = Rules.Check(request.Packet);
        var owner = caller.Account;
        if (draft.Joint && !identities.Has(owner, Protocol.Spouse)) throw new FilingError(409, "second_filer_required");
        string Digest(Guid id) => draft.Consent(identities.Instance, owner, id, request.CaseId, request.FederalId);
        return ledger.Run(tx =>
        {
            var now = clock.GetUtcNow();
            if (tx.ByRequest(owner, request.RequestId) is { } prior)
            {
                if (Digest(prior.Receipt.Id) != prior.Receipt.Digest) throw new FilingError(409, "request_changed");
                return Expire(tx, prior, now);
            }
            if (draft.Jurisdiction != "US")
            {
                if (request.FederalId is not Guid parent) throw new FilingError(409, "federal_required");
                var federal = tx.ById(owner, parent);
                if (federal.Receipt is not { Jurisdiction: "US", Phase: Phase.SimulatedAccepted } ||
                    federal.Receipt.CaseId != request.CaseId || federal.Receipt.Year != request.Packet.Year ||
                    federal.Edition != request.Packet.Edition || federal.FederalDigest != draft.FederalDigest)
                    throw new FilingError(409, "federal_mismatch");
            }
            else if (request.FederalId != null) throw new FilingError(400, "unexpected_parent");
            var slot = Ledger.Session.Slot(request.CaseId, request.Packet.Year, draft.Form, draft.Jurisdiction);
            if (tx.Active(owner, slot) is { } active && Expire(tx, active, now).Phase != Phase.Expired)
                throw new FilingError(409, "case_already_staged");
            var id = Guid.NewGuid();
            var r = new Receipt(id, request.CaseId, request.RequestId, request.Packet.Year, draft.Form,
                draft.Jurisdiction, request.FederalId, Digest(id), Phase.AwaitingApproval,
                draft.Joint ? [Protocol.Filer, Protocol.Spouse] : [Protocol.Filer],
                [], now, now.AddMinutes(30), null, null);
            return tx.Save(new Entry(owner, r, draft.FederalDigest, request.Packet.Edition, r.Expires));
        });
    }

    internal static Receipt Expire(Ledger.Session tx, Entry entry, DateTimeOffset now)
    {
        var r = entry.Receipt;
        if (r.Phase is Phase.AwaitingApproval or Phase.Queued && !Rules.Supports(r.Year, entry.Edition))
            return tx.Save(entry with { Receipt = r with { Phase = Phase.Expired, Reason = "edition_changed" }, Due = null });
        // Match the millisecond precision of the durable due index.
        return r.Phase == Phase.AwaitingApproval && r.Expires.ToUnixTimeMilliseconds() <= now.ToUnixTimeMilliseconds()
            ? tx.Save(entry with { Receipt = r with { Phase = Phase.Expired }, Due = null })
            : r;
    }

    public Receipt Read(Caller caller, Guid id) =>
        ledger.Run(tx => Expire(tx, tx.ById(caller.Account, id), clock.GetUtcNow()));
    public ChangePage Changes(Caller caller, long after) =>
        after < 0 ? throw new FilingError(400, "invalid_cursor") :
            ledger.Run(tx => tx.Changes(caller.Account, after), readOnly: true);

    public Receipt Approve(Caller caller, Guid id, Approval input)
    {
        Allow(caller.Role != Protocol.Stager);
        var receipt = ledger.Run(tx =>
        {
            var now = clock.GetUtcNow();
            var entry = tx.ById(caller.Account, id);
            var r = Expire(tx, entry, now);
            Allow(r.RequiredApprovals.Contains(caller.Role));
            if (r.Phase == Phase.Expired) return r;
            if (!input.ConfirmSimulation || input.Digest != r.Digest)
                throw new FilingError(409, "review_required");
            if (r.Approved.Contains(caller.Role)) return r;
            if (r.Phase != Phase.AwaitingApproval) throw new FilingError(409, "closed");
            string[] signed = [..r.Approved, caller.Role];
            bool ready = r.RequiredApprovals.All(signed.Contains);
            return tx.Save(entry with
            {
                Receipt = r with { Approved = signed, Phase = ready ? Phase.Queued : Phase.AwaitingApproval },
                Due = ready ? now : r.Expires
            });
        });
        if (receipt.Phase == Phase.Expired) throw new FilingError(409, "expired");
        if (receipt.Phase == Phase.Queued) wake.Signal();
        return receipt;
    }

    public Receipt Cancel(Caller caller, Guid id) => ledger.Run(tx =>
    {
        var entry = tx.ById(caller.Account, id);
        var r = Expire(tx, entry, clock.GetUtcNow());
        Allow(caller.Role == Protocol.Stager || r.RequiredApprovals.Contains(caller.Role));
        if (r.Phase is Phase.Expired or Phase.Cancelled) return r;
        if (r.Phase != Phase.AwaitingApproval) throw new FilingError(409, "closed");
        return tx.Save(entry with { Receipt = r with { Phase = Phase.Cancelled }, Due = null });
    });
}
