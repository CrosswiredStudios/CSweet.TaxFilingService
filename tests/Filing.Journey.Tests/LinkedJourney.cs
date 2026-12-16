using CSweet.TaxEngine;
using CSweet.TaxFiling.Cli;
using CSweet.TaxFiling.Contracts;
using System.Text.Json;

namespace Filing.Journey.Tests;

[Trait("Category", "AgentHarness")]
public sealed class LinkedJourney : IDisposable
{
    private readonly string dir = Directory.CreateTempSubdirectory("linked-simulation-").FullName;
    private readonly Guid batch = Guid.NewGuid();
    private string Plan => Path.Combine(dir, "plan.json");
    private string Write(string name, string text)
    {
        File.WriteAllText(Path.Combine(dir, name), text);
        return name;
    }

    private void Setup(string household, string north, string south, string second = "spouse", string member = "alpha")
    {
        Write("plan.json", JsonSerializer.Serialize(new
        {
            batch,
            household = Write("home.txt", household),
            partnerships = new[]
            {
                new { file = Write("north.txt", north), member = "alpha", recipient = "primary" },
                new { file = Write("south.txt", south), member, recipient = second }
            }
        }));
    }

    // When an annual run is supplied, compare the real callbacks with the exact
    // drafts sent through PDF generation, then exercise those saved files.
    private static string FromRun(string name, string actual)
    {
        string? root = Environment.GetEnvironmentVariable("CSWEET_TEST_PACKET_2025_DIR");
        if (string.IsNullOrWhiteSpace(root)) return actual;
        string saved = LinkedPlan.ReadText(Path.Combine(root, "forms-" + name + "25.txt"));
        // Display-only state bullet order can change between processes.
        // Compare every numeric packet line and all ordered private markers.
        static string[] Evidence(string text) => text.ReplaceLineEndings("\n").Split('\n')
            .Where(s => s.StartsWith("CA-", StringComparison.Ordinal)).ToArray();
        Assert.Equal(Evidence(actual), Evidence(saved));
        foreach (var region in new[] { "US", "CA" })
            Assert.Equal(Rules.Check(DraftReader.Project(actual, region)), Rules.Check(DraftReader.Project(saved, region)));
        return saved;
    }

    [Theory]
    [InlineData(false, true, "ordinary", "113.46")]
    [InlineData(false, false, "ocr-annual-household", "2959.42")]
    [InlineData(false, true, "rental-qbi", "1859.42")]
    [InlineData(true, true, "rental-allocate", "2409.42")]
    public async Task PhotoToLinkedLlcAndHouseholdReceipts(bool sameFiler, bool rentals, string sample, string due)
    {
        var agent = new TaxPrepInterview();
        bool ordinary = sample == "ordinary";
        string north = FromRun(ordinary ? "ordinary-north" : "ocr-annual-north",
            await agent.ServiceLlc("north", ordinary ? 0 : 3000, false));
        string south = FromRun(ordinary ? "ordinary-south" : sameFiler ? "allocate-south" : "ocr-annual-south",
            await agent.ServiceLlc("south", ordinary ? 0 : 2000, sameFiler));
        string home = FromRun(sample, await agent.LinkedHousehold(sameFiler, rentals,
            ordinary ? PaidMembers.Neither : PaidMembers.Both));
        if (ordinary)
        {
            Assert.DoesNotContain("|services=", home);
            const string marker = "|earn=12000,12000";
            Assert.Contains(marker, home);
            foreach (var split in new[] { "0,0", "11999:1,0", "0,11999:1" })
            {
                Setup(home.Replace(marker, marker + "|services=" + split), north, south);
                Assert.Throws<InvalidDataException>(() => LinkedPlan.Read(Plan));
            }
        }
        if (!rentals)
        {
            const string marker = "|qbiMembers=north:primary,south:spouse";
            Assert.Contains(marker, home);
            foreach (var bad in new[] { "|qbiMembers=south:spouse,north:primary", "|qbiMembers=north:primary",
                "|qbiMembers=north:primary,south:primary", marker + marker, marker + "|qbiRent=birch:162,loft:no" })
            {
                Setup(home.Replace(marker, bad), north, south);
                Assert.Throws<InvalidDataException>(() => LinkedPlan.Read(Plan));
            }
            Setup(home.Replace(marker, ""), north, south);
            var old = LinkedPlan.Read(Plan);
            Assert.Equal(6, old.ReturnCount);
            Setup(home, north, south);
            Assert.NotEqual(old.Digest, LinkedPlan.Read(Plan).Digest);
        }
        Assert.Contains("37=" + due, home);
        Setup(home, north, south, sameFiler ? "primary" : "spouse");
        var plan = LinkedPlan.Read(Plan);
        Assert.Equal(6, plan.ReturnCount);
        await using var server = new SimulationServer();
        await server.Start();
        Task<Receipt[]> Advance() => LinkedPlan.Read(Plan).Advance(server.For("stager"), server.Account, plan.Digest);
        var first = await Advance();
        Assert.Equal(2, first.Length);
        Assert.Equal(new[] { "LLC 1", "LLC 2" }, first.Select(r => plan.Label(r.CaseId)));
        Assert.All(first, r => Assert.Equal(("1065", "US"), (r.Form, r.Jurisdiction)));
        var ids = new HashSet<Guid>();
        for (int step = 0; step < 4; step++)
        {
            var pending = (await Advance()).Where(r => r.Phase == Phase.AwaitingApproval).ToArray();
            Assert.Equal(step < 2 ? 2 : 1, pending.Length);
            foreach (var receipt in pending)
            {
                Assert.True(ids.Add(receipt.Id));
                Assert.Equal(step < 2 ? "1065" : "1040", receipt.Form);
                Assert.Equal(step % 2 == 0 ? "US" : "CA", receipt.Jurisdiction);
                var packet = plan.Match(receipt, server.Instance, server.Account);
                string json = JsonSerializer.Serialize(packet);
                foreach (string name in new[] { "alpha", "north", "south", "birch", "loft", "CA-", "home.txt" })
                    Assert.DoesNotContain(name, json);
                var signed = await server.For("filer").ApproveAsync(receipt.Id, new(receipt.Digest, true));
                if (step >= 2)
                {
                    Assert.Equal("Household", plan.Label(receipt.CaseId));
                    Assert.Equal(Phase.AwaitingApproval, signed.Phase);
                    await server.Start();
                    var replay = (await Advance()).Single(r => r.Id == receipt.Id);
                    Assert.Equal(Protocol.Filer, Assert.Single(replay.Approved));
                    var spouse = server.For("spouse");
                    Assert.Equal("review_required", (await Assert.ThrowsAsync<FilingException>(() =>
                        spouse.ApproveAsync(receipt.Id, new(first[0].Digest, true)))).Code);
                    await spouse.ApproveAsync(receipt.Id, new(receipt.Digest, true));
                }
                var result = await SimulationServer.Result(server.For("stager"), receipt.Id);
                Assert.Equal(Phase.SimulatedAccepted, result.Phase);
                Assert.StartsWith("SIM-", result.SimulationReference);
                if (step == 0) await server.Start();
            }
        }
        await server.Start();
        var final = await Advance();
        Assert.Equal(6, final.Length);
        Assert.Equal(3, final.Select(r => r.CaseId).Distinct().Count());
        Assert.All(final, r => Assert.Equal(Phase.SimulatedAccepted, r.Phase));
        foreach (var state in final.Where(r => r.Jurisdiction == "CA"))
            Assert.Equal(final.Single(r => r.CaseId == state.CaseId && r.Jurisdiction == "US").Id, state.FederalId);
        var changes = await server.For("stager").ChangesAsync();
        Assert.True(ids.SetEquals(changes.Items.Select(e => e.Submission.Id)));
        Assert.True(ids.SetEquals(final.Select(r => r.Id)));
    }

    [Fact]
    public async Task MixedMembersPreserveOrdinaryShareWithoutInventingServicePay()
    {
        var agent = new TaxPrepInterview();
        var north = await agent.ServiceLlc("north", 3000, false);
        var south = await agent.ServiceLlc("south", 0, false);
        var home = await agent.LinkedHousehold(false, true, PaidMembers.NorthOnly);
        const string split = "|services=12000:3000,0";
        Assert.Contains(split, home);
        Assert.Contains("37=1161.28", home);
        Setup(home, north, south);
        Assert.Equal(6, LinkedPlan.Read(Plan).ReturnCount);
        Setup(home.Replace(split, "|services=12000:3000,11999:1"), north, south);
        Assert.Throws<InvalidDataException>(() => LinkedPlan.Read(Plan));
    }

    [Fact]
    public async Task CorrectedMemberCannotReuseLinkedSnapshotOrStageHouseholdAfterRejection()
    {
        var agent = new TaxPrepInterview();
        string north = await agent.ServiceLlc("north", 3000, false);
        string south = await agent.ServiceLlc("south", 2000, true);
        string home = await agent.LinkedHousehold(true, true);
        Setup(home, north, south, "primary");
        var original = LinkedPlan.Read(Plan);
        var other = await new TaxPrepInterview().ServiceLlc("south", 2000, false);
        Assert.Equal(Rules.Check(DraftReader.Project(south, "CA")), Rules.Check(DraftReader.Project(other, "CA")));
        void Invalid() => Assert.Throws<InvalidDataException>(() => LinkedPlan.Read(Plan));
        const string services = "|services=12000:3000,12000:2000";
        Assert.Contains(services, home);
        Setup(home.Replace(services, ""), north, south, "primary");
        Invalid();
        Setup(home, north, other, "primary"); // same taxable income, different code C
        Invalid();
        Setup(home, north, north, "primary");
        Invalid();
        Setup(home, north, south, "spouse");
        Invalid();
        Setup(home, north, south, "primary", "beta");
        Invalid();
        Setup(home.Replace("|annual=480,480", "|annual=481,479"), north, south, "primary");
        Invalid();
        string swapped = home.Replace("B1=11054 B2=10897", "B1=10897 B2=11054");
        Assert.NotEqual(home, swapped);
        DraftReader.Project(swapped, "CA"); // passes numeric checks with the same total
        Setup(swapped, north, south, "primary");
        Invalid();
        Setup(home, north, await agent.Draft(true, "south"), "primary");
        Invalid();

        // Keep the numbers but edit a supporting detail. The old local review
        // must fail before any server writes, even with the same packet digest.
        Setup(home, north, south.Replace("12000:0:0", "12000:100:0"), "primary");
        var changed = LinkedPlan.Read(Plan);
        Assert.NotEqual(original.Digest, changed.Digest);
        await using var server = new SimulationServer();
        await server.Start(reject: true);
        var stager = server.For("stager");
        await Assert.ThrowsAsync<InvalidDataException>(() => changed.Advance(stager, server.Account, original.Digest));
        Assert.Empty((await stager.ChangesAsync()).Items);
        var pair = await original.Advance(stager, server.Account, original.Digest);
        Assert.Throws<InvalidDataException>(() => changed.Match(pair[0], server.Instance, server.Account));
        await server.For("filer").ApproveAsync(pair[0].Id, new(pair[0].Digest, true));
        Assert.Equal(Phase.SimulatedRejected, (await SimulationServer.Result(stager, pair[0].Id)).Phase);
        await server.Start();
        var replay = await original.Advance(server.For("stager"), server.Account, original.Digest);
        Assert.Equal(pair.Select(r => r.Id), replay.Select(r => r.Id));
        Assert.Equal(Phase.SimulatedRejected, replay[0].Phase);
        Assert.Equal(Phase.AwaitingApproval, replay[1].Phase);
    }

    public void Dispose() => Directory.Delete(dir, true);
}
