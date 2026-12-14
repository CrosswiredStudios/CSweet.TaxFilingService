using CSweet.TaxEngine;
using CSweet.TaxFiling.Contracts;
using System.Text.Json;

namespace Filing.Journey.Tests;

[Trait("Category", "AgentHarness")]
public class FilingJourney
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TaxPrepThroughPrivateOperatorReconcilesFederalAndStateAfterRestart(bool partnership)
    {
        var interview = new TaxPrepInterview();
        var reply = await interview.Draft(partnership);
        var us = DraftReader.Project(reply, "US");
        var ca = DraftReader.Project(reply, "CA");
        Assert.DoesNotContain("north", JsonSerializer.Serialize(ca));
        Assert.DoesNotContain("birch", JsonSerializer.Serialize(ca));
        Assert.Null(us.State);
        Assert.Contains(partnership ? "CA nexus llc" : "CA resident california", ca.State);
        if (!partnership)
        {
            Assert.Contains("5=4400", us.Federal.Single(s => s.StartsWith("8812 ")));
            Assert.Equal(2, us.Federal.Count(s => s.StartsWith("SE-")));
        }

        await using var server = new SimulationServer();
        await server.Start();
        var client = server.For("stager");
        var filer = server.For("filer");
        Assert.Equal("SimulationOnly", (await client.InfoAsync()).Mode);
        await Assert.ThrowsAsync<FilingException>(() => server.For("filer", Guid.NewGuid()).InfoAsync());
        var request = new StageRequest(Guid.NewGuid(), Guid.NewGuid(), us, null, true);
        var originals = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => client.StageAsync(request)));
        var first = originals[0];
        Assert.All(originals, x => Assert.Equal(first.Id, x.Id));
        Assert.Equal(Phase.AwaitingApproval, first.Phase);
        var state = request with { RequestId = Guid.NewGuid(), Packet = ca, FederalId = first.Id };
        Assert.Equal("federal_mismatch", (await Assert.ThrowsAsync<FilingException>(() => client.StageAsync(state))).Code);
        await Assert.ThrowsAsync<FilingException>(() => client.ApproveAsync(first.Id, new(first.Digest, true)));
        await Assert.ThrowsAsync<FilingException>(() => filer.ApproveAsync(first.Id, new("stale", true)));
        await Assert.ThrowsAsync<FilingException>(() => filer.ApproveAsync(first.Id, new(first.Digest, false)));
        if (!partnership)
        {
            var awaiting = await filer.ApproveAsync(first.Id, new(first.Digest, true));
            Assert.Equal(Phase.AwaitingApproval, awaiting.Phase);
            Assert.Single((await filer.ApproveAsync(first.Id, new(first.Digest, true))).Approved);
        }
        await server.Start();
        client = server.For("stager");
        var replayed = await client.StageAsync(request);
        Assert.Equal(first.Id, replayed.Id);
        Assert.Equal(first.Digest, Rules.Check(us).Consent(server.Instance, server.Account, first.Id, request.CaseId, null));
        await server.For(partnership ? "filer" : "spouse").ApproveAsync(first.Id, new(first.Digest, true));
        var accepted = await SimulationServer.Result(client, first.Id);
        Assert.Equal(Phase.SimulatedAccepted, accepted.Phase);
        Assert.StartsWith("SIM-", accepted.SimulationReference);
        var linked = await client.StageAsync(state);
        Assert.Equal(accepted.Id, linked.FederalId);
        Assert.Empty(linked.Approved);
        Assert.NotEqual(first.Digest, linked.Digest);
        foreach (string role in linked.RequiredApprovals)
            await server.For(role).ApproveAsync(linked.Id, new(linked.Digest, true));
        Assert.Equal(Phase.SimulatedAccepted, (await SimulationServer.Result(client, linked.Id)).Phase);

        await server.Start();
        client = server.For("stager");
        Assert.Equal(first.Id, (await client.StageAsync(request)).Id);
        await Assert.ThrowsAsync<FilingException>(() => client.StageAsync(request with { RequestId = Guid.NewGuid() }));
        var page = await client.ChangesAsync();
        Assert.Equal(new[] { first.Id, linked.Id }, page.Items.Where(i => i.Submission.Phase == Phase.SimulatedAccepted)
            .Select(i => i.Submission.Id));
        Assert.Empty((await client.ChangesAsync(page.NextCursor)).Items);
    }

    [Fact]
    public async Task TwoPartnershipsStaySeparateAndIndependentOperatorsCannotShareConsent()
    {
        var interview = new TaxPrepInterview();
        var north = DraftReader.Project(await interview.Draft(true, "north"), "US");
        var south = DraftReader.Project(await interview.Draft(true, "south"), "US");
        await using var first = new SimulationServer();
        await using var second = new SimulationServer();
        await first.Start();
        await second.Start();
        var primary = first.For("stager");
        var independent = second.For("stager");
        var request = new StageRequest(Guid.NewGuid(), Guid.NewGuid(), north, null, true);
        var a = await primary.StageAsync(request);
        var b = await primary.StageAsync(new(Guid.NewGuid(), Guid.NewGuid(), south, null, true));
        Assert.NotEqual(a.Digest, b.Digest);
        Assert.Empty((await independent.ChangesAsync()).Items);
        Assert.Equal("not_found", (await Assert.ThrowsAsync<FilingException>(() => independent.ReadAsync(a.Id))).Code);
        var other = await independent.StageAsync(request);
        Assert.NotEqual(a.Digest, other.Digest);
        await Assert.ThrowsAsync<FilingException>(() => second.For("filer").ApproveAsync(other.Id, new(a.Digest, true)));
        await first.For("filer").ApproveAsync(a.Id, new(a.Digest, true));
        Assert.Equal(Phase.SimulatedAccepted, (await SimulationServer.Result(primary, a.Id)).Phase);
        Assert.Equal(Phase.AwaitingApproval, (await primary.ReadAsync(b.Id)).Phase);
        Assert.Equal(Phase.AwaitingApproval, (await independent.ReadAsync(other.Id)).Phase);
    }

    [Fact]
    public async Task SyntheticOnlyEndpointRejectsUnexpectedFieldsAndAmbiguousAgentData()
    {
        var agent = new TaxPrepInterview();
        var reply = await agent.Draft(true);
        var packet = DraftReader.Project(reply, "US");
        var request = new StageRequest(Guid.NewGuid(), Guid.NewGuid(), packet, null, true);
        await using var server = new SimulationServer();
        await server.Start();
        using var anonymous = new HttpClient { BaseAddress = server.Origin };
        using var refused = await anonymous.GetAsync(Protocol.Root + "/info");
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, refused.StatusCode);
        using var raw = server.Raw();
        string valid = JsonSerializer.Serialize(request, JsonSerializerOptions.Web);
        foreach (var input in new[] { valid.Insert(1, "\"synthetic\":true,"), valid.Insert(1, "\"signer\":\"private-name\","),
            valid.Replace(Rules.Hash, "stale"), valid.Replace("K1 1=", "K1 secret=1 1="),
            valid.Replace("\"synthetic\":true", "\"synthetic\":false") })
        {
            Assert.NotEqual(valid, input);
            using var response = await raw.PostAsync(Protocol.Root + "/submissions",
                new StringContent(input, System.Text.Encoding.UTF8, "application/json"));
            Assert.Equal(System.Net.HttpStatusCode.BadRequest, response.StatusCode);
            Assert.DoesNotContain("private-name", await response.Content.ReadAsStringAsync());
            Assert.True(response.Headers.CacheControl?.NoStore);
        }
        Assert.Empty((await server.For("stager").ChangesAsync()).Items);
    }

    [Fact]
    public async Task RejectedAgentPacketRequiresNewApprovalAndCannotBeAlteredInPlace()
    {
        var agent = new TaxPrepInterview();
        var packet = DraftReader.Project(await agent.Draft(true), "US");
        await using var server = new SimulationServer();
        await server.Start(reject: true);
        var client = server.For("stager");
        var request = new StageRequest(Guid.NewGuid(), Guid.NewGuid(), packet, null, true);
        var edited = packet with { Federal = packet.Federal.Select(x => x.Replace("23=20000", "23=20001")).ToArray() };
        Assert.Equal("invalid_packet", (await Assert.ThrowsAsync<FilingException>(() => client.StageAsync(request with { Packet = edited }))).Code);
        Assert.Empty((await client.ChangesAsync()).Items);
        var staged = await client.StageAsync(request);
        await server.For("filer").ApproveAsync(staged.Id, new(staged.Digest, true));
        Assert.Equal(Phase.SimulatedRejected, (await SimulationServer.Result(client, staged.Id)).Phase);
        await agent.Say("partner east 11000 0");
        Assert.DoesNotContain("CSWEET-2026/1", await agent.Say("form drafts"));
        await agent.Say("partner west 9000 0");
        await agent.Say("records checked");
        var corrected = request with { Packet = DraftReader.Project(await agent.Say("form drafts"), "US") };
        await server.Start();
        client = server.For("stager");
        Assert.Equal("request_changed", (await Assert.ThrowsAsync<FilingException>(() => client.StageAsync(corrected))).Code);
        var second = await client.StageAsync(corrected with { RequestId = Guid.NewGuid() });
        var filer = server.For("filer");
        await Assert.ThrowsAsync<FilingException>(() => filer.ApproveAsync(second.Id, new(staged.Digest, true)));
        await filer.ApproveAsync(second.Id, new(second.Digest, true));
        Assert.Equal(Phase.SimulatedAccepted, (await SimulationServer.Result(client, second.Id)).Phase);
    }
}
