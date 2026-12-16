using CSweet.TaxEngine;
using CSweet.TaxFiling.Cli;
using CSweet.TaxFiling.Contracts;
using System.Text.Json;
using System.Text.Json.Serialization;

Console.Error.WriteLine("SIMULATION ONLY. Synthetic examples only. No tax return will be filed.");
var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
{
    WriteIndented = true, Converters = { new JsonStringEnumConverter<Phase>() }
};
try
{
    if (args is ["check-linked", var file])
    {
        var plan = LinkedPlan.Read(file);
        Console.WriteLine(JsonSerializer.Serialize(new { plan.Digest, plan.ReturnCount }, options));
        return 0;
    }
    if (args is not [var address, var credentialFile, var command, .. var rest]) return Usage();
    var key = JsonSerializer.Deserialize<Credential>(File.ReadAllBytes(credentialFile), options)!;
    using var client = new FilingClient(new Uri(address), key.Instance, key.Token,
        Environment.GetEnvironmentVariable("FILING_LOCAL_TEST") == "1");
    var info = await client.InfoAsync();
    if (info.Mode != Protocol.Simulation || info.Protocol != Protocol.Version || info.Instance != key.Instance) throw new InvalidDataException();
    switch (command)
    {
        case "info": Print(info); break;
        case "changes": Print(await client.ChangesAsync(rest.Length == 0 ? 0 : long.Parse(rest.Single()))); break;
        case "status": Print(await client.ReadAsync(Guid.Parse(rest.Single()))); break;
        case "cancel": Print(await client.CancelAsync(Guid.Parse(rest.Single()))); break;
        case "reconcile": Print(await client.ReconcileAsync(Guid.Parse(rest.Single()))); break;
        case "stage" when rest.Length is 4 or 5:
        {
            var packet = LoadSupported(rest[3], rest[2]);
            var request = new StageRequest(Guid.Parse(rest[1]), Guid.Parse(rest[0]), packet,
                rest.Length == 5 ? Guid.Parse(rest[4]) : null, true);
            var receipt = await client.StageAsync(request);
            Check(receipt, packet);
            Print(receipt);
            break;
        }
        case "stage-linked" when rest.Length == 2:
        {
            var plan = LinkedPlan.Read(rest[0]);
            var results = await plan.Advance(client, key.Account, rest[1]);
            Print(results.Select(receipt => new { source = plan.Label(receipt.CaseId), receipt }));
            break;
        }
        case "approve-linked" when rest.Length == 3:
        case "approve" when rest.Length == 2:
        {
            var receipt = await client.ReadAsync(Guid.Parse(rest[0]));
            ReviewPacket packet;
            if (command == "approve-linked")
            {
                var plan = LinkedPlan.Read(rest[1]);
                plan.Verify(rest[2], info);
                packet = plan.Match(receipt, key.Instance, key.Account);
                Console.WriteLine($"Review {plan.Label(receipt.CaseId)} in the linked plan.");
            }
            else packet = LoadSupported(rest[1], receipt.Jurisdiction);
            Check(receipt, packet);
            if (receipt.Phase != Phase.AwaitingApproval || !receipt.RequiredApprovals.Contains(key.Role) ||
                receipt.Approved.Contains(key.Role) || Console.IsInputRedirected) throw new InvalidOperationException();
            Print(receipt);
            foreach (var line in packet.Federal) Console.WriteLine(line);
            if (packet.State != null) Console.WriteLine(packet.State);
            string challenge = $"SIMULATE {receipt.Digest[..12]}";
            Console.WriteLine($"Review the synthetic figures above. As {key.Role} type {challenge} to approve this simulation.");
            if (Console.ReadLine() != challenge) return 2;
            Print(await client.ApproveAsync(receipt.Id, new(receipt.Digest, true)));
            break;
        }
        default: return Usage();
    }
    return 0;

    ReviewPacket LoadSupported(string file, string area)
    {
        var packet = Load(file, area);
        var key = FormattableString.Invariant($"{packet.Year}/{packet.Edition}");
        if (!info.Editions.Contains(key) || !info.Jurisdictions.Contains(area)) throw new InvalidDataException();
        return packet;
    }
    void Check(Receipt receipt, ReviewPacket packet)
    {
        var draft = Rules.Check(packet);
        if (draft.Consent(key.Instance, key.Account, receipt.Id, receipt.CaseId, receipt.FederalId) != receipt.Digest ||
            receipt.Form != draft.Form || receipt.Jurisdiction != draft.Jurisdiction || receipt.Year != packet.Year)
            throw new InvalidDataException();
    }
    void Print<T>(T value) => Console.WriteLine(JsonSerializer.Serialize(value, options));
}
catch (FilingException ex) { Console.Error.WriteLine($"Request refused ({(int)ex.Status}, {ex.Code})."); return 1; }
catch (Exception e)
{
    Console.Error.WriteLine(args is ["check-linked", ..] or [_, _, "stage-linked" or "approve-linked", ..]
        ? $"Check the local plan, edition, K-1 order, recipient, amounts and current digest ({e.GetType().Name})."
        : $"Check the server, credentials, command and synthetic review file ({e.GetType().Name}).");
    return 1;
}

static ReviewPacket Load(string file, string area)
{
    return DraftReader.Project(LinkedPlan.ReadText(file), area);
}
static int Usage()
{
    Console.Error.WriteLine("""
        CSweet.TaxFiling.Cli check-linked LOCAL_PLAN
        CSweet.TaxFiling.Cli ORIGIN CREDENTIAL_FILE COMMAND
          info | changes [cursor] | status ID | cancel ID | reconcile ID
          stage CASE_GUID REQUEST_GUID US_OR_STATE SYNTHETIC_FILE [FEDERAL_ID]
          stage-linked LOCAL_PLAN PLAN_DIGEST
          approve-linked ID LOCAL_PLAN PLAN_DIGEST
          approve ID SYNTHETIC_FILE
        """);
    return 2;
}
internal sealed record Credential(Guid Instance, Guid Account, string Role, string Token);
