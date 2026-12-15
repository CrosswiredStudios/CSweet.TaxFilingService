using CSweet.TaxEngine;
using CSweet.TaxFiling.Contracts;
using System.Text.Json;

namespace Filing.Journey.Tests;

[Trait("Category", "AgentHarness")]
public sealed class PriorYearJourney
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ConfirmedW2ToLinkedCaliforniaSimulationsSurvivesRestart(bool activities, bool employeeDeductions)
    {
        var agent = new TaxPrepInterview();
        await using var server = new SimulationServer();
        await server.Start();
        var stager = server.For("stager");
        var info = await stager.InfoAsync();
        Assert.Equal(Protocol.Simulation, info.Mode);
        Assert.Equal(Rules.Editions.Select(e => e.Key), info.Editions);
        var requests = new List<(StageRequest Request, Guid Id)>();

        async Task SimulatePair(string result, bool joint)
        {
            Guid caseId = Guid.NewGuid();
            Guid? parent = null;
            foreach (string jurisdiction in new[] { "US", "CA" })
            {
                var packet = DraftReader.Project(result, jurisdiction);
                Assert.Equal(2025, packet.Year);
                Assert.Contains($"2025/{packet.Edition}", info.Editions);
                string serialized = JsonSerializer.Serialize(packet);
                foreach (string excluded in new[] { "north", "south", "birch", "loft", "alpha", "beta", "CA-", "private-example" })
                    Assert.DoesNotContain(excluded, serialized);
                var request = new StageRequest(RequestId: Guid.NewGuid(), CaseId: caseId, packet, parent, true);
                var first = await stager.StageAsync(request);
                Assert.Equal(2025, first.Year);
                Assert.Equal(parent, first.FederalId);
                Assert.Equal(joint ? "1040" : "1065", first.Form);
                Assert.Equal(joint ? 2 : 1, first.RequiredApprovals.Length);
                Assert.Equal(Phase.AwaitingApproval, first.Phase);
                requests.Add((request, first.Id));
                var signed = await server.For("filer").ApproveAsync(first.Id, new(first.Digest, true));
                if (joint)
                {
                    Assert.Equal(Phase.AwaitingApproval, signed.Phase);
                    await server.Start();
                    stager = server.For("stager");
                    var replay = await stager.StageAsync(request);
                    Assert.Equal(first.Id, replay.Id);
                    Assert.Equal(Protocol.Filer, Assert.Single(replay.Approved));
                    await server.For("spouse").ApproveAsync(first.Id, new(first.Digest, true));
                }
                var done = await SimulationServer.Result(stager, first.Id);
                Assert.Equal(Phase.SimulatedAccepted, done.Phase);
                Assert.StartsWith("SIM-", done.SimulationReference);
                parent = first.Id;
            }
        }

        string? north = null, south = null;
        if (activities)
        {
            north = await agent.Entity2025("north", 12000);
            south = await agent.Entity2025("south", 8000);
            await SimulatePair(north, false);
            await SimulatePair(south, false);
        }
        string household = await agent.Household2025(north, south, employeeDeductions);
        var us = DraftReader.Project(household, "US");
        var expected = (activities, employeeDeductions) switch
        {
            (true, true) => "13a=4000 13b=8000 14=43500 15=124500",
            (true, false) => "13a=4000 13b=0 14=35500 15=132500",
            (false, true) => "28=2347 27a=928 32=3275 33=9275",
            _ => "28=1454 27a=928 32=2382 33=8382"
        };
        Assert.Contains(expected, us.Federal.Single(r => r.StartsWith("1040 ")));
        List<(string, string)> changes = activities
            ? [("A14=1000","A14=500"), ("PAh=12000","PAh=11000"), ("B2=8000","B2=9000")]
            : [("16b=3400","16b=3800"), ("27a=928","27a=929")];
        if (employeeDeductions)
        {
            Assert.Contains("44=8000", us.Federal.Single(r => r.StartsWith("S1A ")));
            changes.AddRange([(" 8=6000 ", " 8=6001 "), (" 20=2000 ", " 20=2001 "),
                ("44=8000", "44=8001"), ("13b=8000", "13b=8001")]);
        }
        foreach (var (old, replacement) in changes)
        {
            var edited = us with { Federal = us.Federal.Select(line => line.Replace(old, replacement)).ToArray() };
            Assert.NotEqual(us.Federal, edited.Federal);
            var bad = new StageRequest(Guid.NewGuid(), Guid.NewGuid(), edited, null, true);
            Assert.Equal("invalid_packet", (await Assert.ThrowsAsync<FilingException>(() => stager.StageAsync(bad))).Code);
        }
        if (!activities && !employeeDeductions)
        {
            var sample = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "family-2025.txt"));
            Assert.Equal(Rules.Check(DraftReader.Project(household, "CA")), Rules.Check(DraftReader.Project(sample, "CA")));
        }
        await SimulatePair(household, true);
        await server.Start();
        stager = server.For("stager");
        Assert.Equal(activities ? 6 : 2, requests.Count);
        foreach (var (request, id) in requests) Assert.Equal(id, (await stager.StageAsync(request)).Id);
        var page = await stager.ChangesAsync();
        Assert.Equal(requests.Select(x => x.Id), page.Items.Where(x => x.Submission.Phase == Phase.SimulatedAccepted)
            .Select(x => x.Submission.Id));
        Assert.Empty((await stager.ChangesAsync(page.NextCursor)).Items);
    }

    [Fact]
    public async Task OneCaseAcrossTwoYearsCannotReuseParentsOrConsent()
    {
        var prior = await new TaxPrepInterview().Entity2025("north", 12000);
        var current = await new TaxPrepInterview().Draft(true);
        await using var server = new SimulationServer();
        await server.Start();
        var client = server.For("stager");
        var request = new StageRequest(Guid.NewGuid(), Guid.NewGuid(), DraftReader.Project(prior, "US"), null, true);
        var one = await client.StageAsync(request);
        var filer = server.For("filer");
        await filer.ApproveAsync(one.Id, new(one.Digest, true));
        Assert.Equal(Phase.SimulatedAccepted, (await SimulationServer.Result(client, one.Id)).Phase);
        var next = request with { Packet = DraftReader.Project(current, "US") };
        Assert.Equal("request_changed", (await Assert.ThrowsAsync<FilingException>(() => client.StageAsync(next))).Code);
        var two = await client.StageAsync(next with { RequestId = Guid.NewGuid() });
        Assert.Equal("review_required", (await Assert.ThrowsAsync<FilingException>(() =>
            filer.ApproveAsync(two.Id, new(one.Digest, true)))).Code);
        var crossed = request with { RequestId = Guid.NewGuid(), Packet = DraftReader.Project(current, "CA"), FederalId = one.Id };
        Assert.Equal("federal_mismatch", (await Assert.ThrowsAsync<FilingException>(() => client.StageAsync(crossed))).Code);
        Assert.Equal(Phase.AwaitingApproval, (await client.ReadAsync(two.Id)).Phase);
        Assert.Equal(2, (await client.ChangesAsync()).Items.Select(e => e.Submission.Id).Distinct().Count());
    }
}
