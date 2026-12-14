using CSweet.Agent.SDK;
using CSweet.Agent.Testing;
using CSweet.Agent.Finance.TaxPrep;
using System.Text.Json;

namespace Filing.Journey.Tests;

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

    public async Task<string> Say(string input)
    {
        // Reinstantiate the agent on every callback against retained platform state.
        var host = new AgentTestHost(new TaxPreparer(), platform,
            new(self.ToString(), "Elena", null, "Tax", null, [], null, null, null));
        var turn = Guid.NewGuid();
        int start = platform.Progress.Count;
        var result = await host.DeliverEventAsync(CommunicationEvents.MessageReceived, new
        {
            providerProfileId = Guid.Empty, conversationId = chat.ToString(), userId = user.ToString(),
            message = input, currentMessageContent = input, messageId = turn, turnId = turn, attempt = 0,
            attachments = Array.Empty<CommunicationAttachment>(),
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
