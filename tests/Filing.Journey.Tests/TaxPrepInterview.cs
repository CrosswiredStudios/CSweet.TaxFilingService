using CSweet.Agent.SDK;
using CSweet.TaxEngine;
using CSweet.Agent.Testing;
using CSweet.Agent.Finance.TaxPrep;
using System.Text.Json;

namespace Filing.Journey.Tests;

internal enum PaidMembers { Both, NorthOnly, Neither }

internal sealed class TaxPrepInterview
{
    private readonly Guid self = Guid.NewGuid(), user = Guid.NewGuid(), chat = Guid.NewGuid();
    private readonly AgentTestRuntime platform = new();
    public TaxPrepInterview()
    {
        _ = new OperatingStateFixture(platform);
        var thread = new CommunicationChat(chat, "DM", null, true, true, false, false, DateTimeOffset.UtcNow,
            [new(self, "Elena", "Agent", "Employee"), new(user, "Owner", "Human", "Employee")], null, null, 0);
        platform.RegisterCapability<JsonElement, CommunicationHub>(CommunicationCapabilities.ChatRead, (_, _) =>
            Task.FromResult(new CommunicationHub(self, self, false, true, [thread])));
        platform.RegisterCapability<JsonElement, object>(PlatformCapabilities.FinanceProfileRead, (_, _) =>
            Task.FromResult<object>(new { executiveIds = new[] { user }, reviewerId = self }));
    }

    public async Task<string> Say(string input, Guid? message = null, CommunicationAttachment[]? attachments = null)
    {
        // Reinstantiate the agent on every callback against retained platform state.
        var host = new AgentTestHost(new TaxPreparer(), platform,
            new(self.ToString(), "Elena", null, "Tax", null, [], null, null, null));
        var turn = Guid.NewGuid();
        int start = platform.Progress.Count;
        var result = await host.DeliverEventAsync(CommunicationEvents.MessageReceived, new
        {
            providerProfileId = Guid.Empty, conversationId = chat.ToString(), userId = user.ToString(),
            message = input, currentMessageContent = input, messageId = message ?? turn, turnId = turn, attempt = 0,
            attachments = attachments ?? [],
            context = new Dictionary<string, string> { [CommunicationMessageContextKeys.SenderOrganizationUserId] = user.ToString() }
        }, turn);
        Assert.True(result.Succeeded, result.Error);
        var reply = Assert.Single(platform.Progress.Skip(start).Select(x =>
            x.Deserialize<AgentTurnStreamEvent>(JsonSerializerOptions.Web)!), x => x.IsFinal);
        Assert.Null(reply.Error);
        Assert.Equal(turn, reply.TurnId);
        Assert.Equal(chat.ToString(), reply.ConversationId);
        return reply.Delta;
    }

    private async Task Enter(params string[] inputs)
    {
        foreach (var input in inputs) await Say(input);
    }

    public async Task<string> Entity2025(string alias, int share)
    {
        await Enter($"business 2025 {alias}", "interview", "entity partnership", "members 2", "states CA",
            "state CA nexus", "state CA activity llc", "state CA revenue 30000", "llctax calculate", "state CA paid 800",
            "receipts 30000", "returns 0", "cogs 0", "expenses 10000", "other 0", "depreciation 0",
            "guaranteed 0", "deductions 13=10000", "review owners", $"partner alpha {share} 0 0",
            $"partner beta {20000-share} 0 0", "records checked");
        var entity = await Say("official forms");
        Assert.Contains("CA-LLC/1 alpha,beta", entity);
        return entity;
    }

    public async Task<string> Household2025(string? north = null, string? south = null, bool employeeDeductions = false)
    {
        bool activities = north != null && south != null;
        int wages = activities ? 120000 : 60000, withheld = activities ? 16500 : 6000;
        await ConfirmPhoto(wages, withheld);
        if (employeeDeductions)
        {
            await Enter("review children tips overtime", "magiadds 0", "tips 6000", "overtime 2000");
            Assert.Contains("workpay", await Say("questions"));
            await Enter("workpay single");
        }
        if (activities)
        {
            await Enter("interview", "jobs 1", "properties 2", "k1s 2");
            foreach (var rental in new[] { "birch", "loft" })
                foreach (var fact in new[] { "rent 24000", "rented 310", "personal 0", "repairs 1000", "interest 3000",
                    "expenses 2000", "improvements 0", "building 110000 2024 5 prior sl 2500", "costs 9=600 16=1200 17=200", "confirm" })
                    await Say($"rental {rental} {fact}");
            static string Share(string entity) => DraftReader.Project(entity, "US").Federal
                .First(row => row.StartsWith("K1 1=", StringComparison.Ordinal)).Split(' ')[1].Split('=')[1];
            string a = Share(north!), b = Share(south!);
            foreach (var (alias, owner, share) in new[] { ("north","primary",a), ("south","spouse",b) })
                await Enter($"k1 {alias} {owner} 1065 {share} 0 0 0", $"k1 {alias} {owner} treatment passive passive",
                    $"k1 {alias} {owner} confirm");
            await Enter($"qbi simplified 0 {a} {b}", "qbi confirm");
        }
        await Enter("family 2 0", $"family earned {wages}", "family confirm");
        if (!activities) await Say("eic eligible 2");
        await Enter("resident CA standard 2", "state CA paid 1800", "records checked");
        var result = await Say("official forms");
        if (employeeDeductions) Assert.Contains("CA-WORK/1 single 6000 2000", result);
        Assert.Contains(activities ? "CA-ROWS/1 birch,loft|north:primary,south:spouse|2" : "CA-W2/1 2", result);
        return result;
    }

    private async Task ConfirmPhoto(int wages, int withheld)
    {
        // Script the model only. All parsing, confirmation, calculations and projections run through the public callback.
        var text = JsonSerializer.Serialize(new
        {
            form = "W-2", taxYear = 2025, wages, withheld,
            states = new[] { new { code = "CA", wages, withheld = 1800 } }, unclear = false
        });
        platform.RegisterCapability<JsonElement, object>(PlatformCapabilities.LlmChatStream,
            (_, _) => Task.FromResult<object>(new { text }));
        await Enter("personal 2025", "filing joint");
        var id = Guid.NewGuid();
        var image = new CommunicationAttachment(Guid.NewGuid(), id, "private-example.jpg", "image/jpeg", 4096, new string('A', 64));
        Assert.Contains("Proposal only", await Say("[personal 2025] read w2", id, [image]));
        Assert.DoesNotContain("CSWEET-2025/1", await Say("form drafts"));
        await Enter("confirm w2", "states CA", "state CA resident", "interest 0", "other 0", "profit 0",
            "adjustments 0", "itemized 0", "extra 0", "credits 0", $"payments {withheld} 0 0 0", "review none");
    }

    internal async Task<string> ServiceLlc(string alias, int payment, bool reallocate)
    {
        await Enter($"business 2025 {alias}", "interview", "entity partnership", "members 2", "states CA",
            "state CA nexus", "state CA activity llc", "state CA revenue 30000", "llctax calculate", "state CA paid 800",
            "receipts 30000", "returns 0", "cogs 0", "expenses 10000", "other 0", "depreciation 0",
            $"guaranteed {payment}", $"deductions 13={9000-payment} 14=1000", "state CA annualtax 800",
            "review owners", payment == 0 ? "partner alpha 12000 0" : $"partner alpha 12000 {payment} 0", "partner beta 8000 0 0",
            $"partner alpha se {12000+payment} {(reallocate ? 21000 : 18000)}",
            reallocate ? "partner beta se 8000 9000" : "partner beta se 8000 12000",
            "partner alpha statement ordinary 0 0", "partner beta statement ordinary 0 0",
            "partner alpha capital 6000 1200 12000 0 3600", "partner beta capital 4000 800 8000 0 2400",
            "partner alpha terms 60 60 60 0 0 0 0 600 480", "partner beta terms 40 40 40 0 0 0 0 400 320",
            // The manager worked in the business even when guaranteed pay was zero.
            "partner alpha closing services 120 active",
            "partner beta closing a 80 passive",
            "balance cash 11000 26800 20000 400 300 600 500", "records checked");
        var reply = await Say("official forms");
        Assert.Contains("|annual=480,320", reply);
        Assert.Contains("|close=f:3600:120:active,a:2400:80:passive", reply);
        if (payment == 0) Assert.Contains("K1 1=12000 4c=0 4a=0 4b=0", reply);
        return reply;
    }

    internal async Task<string> LinkedHousehold(bool sameFiler, bool rentalIncome, PaidMembers paid = PaidMembers.Both)
    {
        await ConfirmPhoto(120000, 16500);
        await Enter("interview", "jobs 1", "properties 2", "k1s 2");
        foreach (string rental in new[] { "birch", "loft" })
            foreach (var fact in new[] { "rent 24000", "rented 180", "personal 0", "repairs 1000", "interest 3000",
                "expenses 2000", "improvements 0", "costs 9=600 16=1200 17=200", "building 330000 2025 7", "confirm" })
                await Say($"rental {rental} {fact}");
        var selections = new[] {
            ("k1 north primary", paid != PaidMembers.Neither),
            ("k1 south " + (sameFiler ? "primary" : "spouse"), paid == PaidMembers.Both)
        };
        foreach (var (key, receivesPayment) in selections)
        {
            var preview = await Say(key + " preview alpha");
            var command = preview.Split("Next field · ")[^1].Trim();
            Assert.StartsWith(key + " import alpha ", command);
            Assert.Contains("Imported one unconfirmed", await Say(command));
            var confirm = key + (receivesPayment ? " confirm services" : " confirm");
            Assert.EndsWith(confirm + " linked", await Say(key + " treatment nonpassive passive"));
            await Say(confirm);
        }
        await Enter("sswages 120000", "spousewages 0");
        var proposal = await Say(rentalIncome
            ? "qbi rentals 0 birch:" + (sameFiler ? "no" : "162") + " loft:162"
            : "qbi linked 0");
        Assert.Contains("Proposed deduction", proposal);
        string approval = proposal.Split("Next field · ")[^1].Trim();
        Assert.StartsWith("qbi confirm", approval);
        var (earned, due) = paid switch
        {
            PaidMembers.Both => (146951, 4841),
            PaidMembers.NorthOnly => (145092, 4668),
            PaidMembers.Neither => (142304, 4409),
            _ => throw new ArgumentOutOfRangeException(nameof(paid))
        };
        await Enter(approval, "family 2 0", $"family earned {earned}", "family confirm",
            "resident CA standard 2", "state CA paid 1800", "records checked");
        var reply = await Say("official forms");
        Assert.Contains($"due={due}", reply);
        return reply;
    }

    public async Task<string> Draft(bool partnership, string entity = "north")
    {
        if (partnership)
        {
            await Enter($"business 2026 {entity}", "entity partnership", "states CA", "state CA nexus", "state CA activity llc",
                "state CA revenue 500000", "llctax calculate", "state CA paid 3000", "review owners",
                "receipts 40000", "returns 0", "cogs 0", "other 0", "expenses 20000", "guaranteed 0",
                "depreciation 0", "partner east 10000 0", "partner west 10000 0");
        }
        else
        {
            await Enter("personal 2026", "filing joint", "states CA", "wages 120000", "interest 0", "other 0",
                "profit 0", "adjustments 0", "itemized 0", "extra 0", "credits 0", "paid 3000", "review none");
            foreach (var rental in new[] { "birch", "loft" })
                foreach (var fact in new[] { "rent 24000", "rented 310", "personal 0", "repairs 1000", "interest 3000",
                    "expenses 2000", "improvements 9000", "depreciation 4000", "confirm" })
                    await Say($"rental {rental} {fact}");
            await Enter("k1 north primary 1065 12000 0 500 12500", "k1 south spouse 1065 8000 0 0 8000",
                "sswages 184500", "spousewages 40000", "k1 north primary confirm", "k1 south spouse confirm",
                "family 2 0", "family earned 137000", "family confirm", "state CA resident",
                "resident CA 5000 2000 12000 100 20", "state CA paid 4900");
        }
        Assert.DoesNotContain("CSWEET-2026/1", await Say("form drafts"));
        await Say("records checked");
        var draft = await Say("form drafts");
        Assert.Contains("CSWEET-2026/1", draft);
        Assert.Equal(draft, await Say("form drafts"));
        return draft;
    }
}
