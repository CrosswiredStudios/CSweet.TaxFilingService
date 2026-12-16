using CSweet.TaxEngine;
using CSweet.TaxFiling.Contracts;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace CSweet.TaxFiling.Cli;

// A local plan is never a server request. Only the existing numeric projection
// and opaque identifiers cross the process boundary.
internal sealed class LinkedPlan
{
    private sealed record Source(string File, string Member, string Recipient);
    private sealed record Input(Guid Batch, string Household, Source[] Partnerships);
    private sealed record Pair(Guid Case, string Key, ReviewPacket Us, ReviewPacket State);
    private readonly Pair[] companies;
    private readonly Pair personal;
    internal string Digest { get; }
    internal int ReturnCount => 2 * (companies.Length + 1);

    internal static LinkedPlan Read(string file)
    {
        string folder = Path.GetDirectoryName(Path.GetFullPath(file))!;
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            AllowDuplicateProperties = false,
            RespectRequiredConstructorParameters = true,
            RespectNullableAnnotations = true
        };
        var input = JsonSerializer.Deserialize<Input>(ReadText(file), options) ?? throw new InvalidDataException();
        return new(input, name =>
        {
            if (!Regex.IsMatch(name, @"\A[a-zA-Z0-9][a-zA-Z0-9_-]{0,100}\.txt\z")) throw new InvalidDataException();
            return ReadText(Path.Combine(folder, name));
        });
    }

    internal static string ReadText(string file) => new FileInfo(file).Length is > 0 and <= 512000
        ? File.ReadAllText(file).ReplaceLineEndings("\n").TrimEnd() : throw new InvalidDataException();

    private LinkedPlan(Input input, Func<string, string> read)
    {
        if (input.Batch == Guid.Empty || input.Partnerships.Length is < 1 or > 4 ||
            input.Partnerships.Any(p => p == null)) throw new InvalidDataException();

        var home = read(input.Household);
        var businesses = input.Partnerships.Select(s => (Text: read(s.File), s.Member, s.Recipient)).ToArray();
        Pair Project(string text, string key) => new(Id($"{input.Batch:D}|{key}"), key,
            DraftReader.Project(text, "US"), DraftReader.Project(text, "CA"));
        personal = Project(home, "personal");
        string[] aliases = personal.Us.Year switch
        {
            2025 => CaliforniaMembers2025.Compare(home, personal.State, businesses),
            _ => throw new InvalidDataException()
        };
        companies = businesses.Select((s, i) => Project(s.Text, "business:" + aliases[i])).ToArray();
        if (companies.Any(p => p.Us.Year != personal.Us.Year || p.Us.Edition != personal.Us.Edition ||
                Rules.Check(p.Us).Form != "1065")) throw new InvalidDataException();

        // Bind the whole local snapshot, including member evidence omitted from ReviewPacket.
        // A corrected file cannot inherit an older request or a prior approval.
        Digest = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            input.Batch, Home = Hash(home),
            Members = businesses.Select(s => new { Source = Hash(s.Text), s.Member, s.Recipient })
        })));
    }

    private static byte[] Hash(string text) => SHA256.HashData(Encoding.UTF8.GetBytes(text));
    private static Guid Id(string key) => new(Hash("linked-simulation-v1|" + key).AsSpan(0, 16));
    private Guid RequestId(Pair pair, string region) => Id($"{Digest}|{pair.Key}|{region}");

    internal void Verify(string digest, ServiceInfo info)
    {
        if (digest != Digest || info.Mode != Protocol.Simulation || info.Protocol != Protocol.Version ||
            !info.Editions.Contains(FormattableString.Invariant($"{personal.Us.Year}/{personal.Us.Edition}")) ||
            !info.Jurisdictions.Contains("US") || !info.Jurisdictions.Contains("CA"))
            throw new InvalidDataException();
    }

    internal string Label(Guid id)
    {
        if (id == personal.Case) return "Household";
        int index = Array.FindIndex(companies, p => p.Case == id);
        return index < 0 ? throw new InvalidDataException() : $"LLC {index + 1}";
    }

    internal ReviewPacket Match(Receipt receipt, Guid instance, Guid account)
    {
        var pair = companies.Append(personal).Single(p => p.Case == receipt.CaseId);
        var packet = receipt.Jurisdiction == "US" ? pair.Us : pair.State;
        var draft = Rules.Check(packet);
        if (receipt.RequestId != RequestId(pair, draft.Jurisdiction) || receipt.Year != packet.Year ||
            receipt.Form != draft.Form || receipt.Jurisdiction != draft.Jurisdiction ||
            (receipt.FederalId == null) != (draft.Jurisdiction == "US") ||
            draft.Consent(instance, account, receipt.Id, pair.Case, receipt.FederalId) != receipt.Digest)
            throw new InvalidDataException();
        return packet;
    }

    // One bounded pass. Replaying stage returns the durable receipt even if the
    // last call lost its response. Never approve or retry a closed attempt here.
    internal async Task<Receipt[]> Advance(FilingClient client, Guid account, string digest)
    {
        var info = await client.InfoAsync();
        Verify(digest, info);
        var receipts = new List<Receipt>();
        async Task<bool> StagePair(Pair pair)
        {
            Guid? parent = null;
            foreach (var packet in new[] { pair.Us, pair.State })
            {
                var region = parent == null ? "US" : "CA";
                var request = new StageRequest(RequestId(pair, region), pair.Case, packet, parent, true);
                var receipt = await client.StageAsync(request);
                if (receipt.CaseId != pair.Case || receipt.RequestId != request.RequestId ||
                    receipt.FederalId != parent) throw new InvalidDataException();
                Match(receipt, info.Instance, account);
                receipts.Add(receipt);
                if (receipt.Phase != Phase.SimulatedAccepted) return false;
                parent = receipt.Id;
            }
            return true;
        }
        bool complete = true;
        foreach (var company in companies) complete &= await StagePair(company);
        if (complete) await StagePair(personal);
        return receipts.ToArray();
    }
}
