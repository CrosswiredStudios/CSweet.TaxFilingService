using CSweet.TaxEngine;
using CSweet.TaxFiling.Contracts;
using CSweet.TaxFilingService;
using Microsoft.Extensions.Configuration;

namespace Filing.Tests;

public sealed class LifecycleTests : IDisposable
{
    private readonly string folder = Directory.CreateTempSubdirectory("ledger-").FullName;
    private readonly Guid instance = Guid.NewGuid();
    private readonly Caller stage = new(Guid.NewGuid(), Protocol.Stager);
    private readonly Clock time = new();
    private Caller Filer => stage with { Role = Protocol.Filer };
    private string Db => Path.Combine(folder, "test.db");
    private readonly Ledger ledger;
    private readonly Credentials credentials;
    private readonly SubmissionFlow service;
    private static readonly ReviewPacket Wages = new(2026, Rules.Hash,
        ["1040 status=1 1a=50510 1z=50510 2b=0 8=0 9=50510 10=0 11a=50510 11b=50510 12e=16100 12f=0 13a=0 14=16100 15=34410 16=3883 18=3883 19=0 21=0 22=3883 23=0 24a=3883 24c=3883 25a=10268 25b=0 25c=0 25d=10268 26=0 28=0 33=10268 34=6385"], null);
    private static StageRequest New() => new(Guid.NewGuid(), Guid.NewGuid(), Wages, null, true);

    public LifecycleTests()
    {
        ledger = new(Db, instance);
        credentials = new(new OperatorProfile(instance, [
            new(stage.Account, stage.Role, new string('A', 64)),
            new(stage.Account, Protocol.Filer, new string('B', 64))]));
        service = new(ledger, credentials, time, new Wake());
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 20, 12, 00, 00, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class LostReply(bool persist) : ISimulationAuthority
    {
        public int Attempts { get; private set; }
        public void AcknowledgeLater(Receipt receipt) => delivered.Add((receipt.Id, receipt.Digest));
        private readonly HashSet<(Guid, string)> delivered = [];
        public Task SubmitAsync(Guid id, string digest, CancellationToken ct)
        {
            Attempts++;
            if (persist) delivered.Add((id, digest));
            throw new IOException();
        }

        public Task<string?> LookupAsync(Guid id, string digest, CancellationToken ct) =>
            Task.FromResult(delivered.Contains((id, digest)) ? "SIM_ACCEPTED" : null);
    }

    [Fact]
    public void IsolatedAccountsCannotReadApproveCancelOrObserveOtherSubmissions()
    {
        var other = Filer with { Account = Guid.NewGuid() };
        var r = service.Stage(stage, New());
        Assert.Equal(404, Assert.Throws<FilingError>(() => service.Read(other, r.Id)).Status);
        Assert.Equal(404, Assert.Throws<FilingError>(() => service.Approve(other, r.Id, new(r.Digest, true))).Status);
        Assert.Equal(404, Assert.Throws<FilingError>(() => service.Cancel(other, r.Id)).Status);
        Assert.Empty(service.Changes(other, 0).Items);
        Assert.Single(service.Changes(stage, 0).Items);
    }

    [Fact]
    public void OfflineEnrollmentAndRotationPreserveOtherAccountsAndDoNotOverwriteSecrets()
    {
        var original = Path.Combine(folder, "a");
        var expanded = Path.Combine(folder, "b");
        var rotated = Path.Combine(folder, "c");
        Credentials.Initialize(original);
        var first = ServiceHost.Profile(Path.Combine(original, "operator.json"));
        Credentials.Initialize(expanded, first);
        var second = ServiceHost.Profile(Path.Combine(expanded, "operator.json"));
        var account = first.Keys[0].Account;
        Assert.Equal(first.Instance, second.Instance);
        Assert.Equal(2, second.Keys.Select(k => k.Account).Distinct().Count());
        Assert.Throws<IOException>(() => Credentials.Initialize(original, second, account));
        Credentials.Initialize(rotated, second, account);
        var third = ServiceHost.Profile(Path.Combine(rotated, "operator.json"));
        Assert.Equal(first.Instance, third.Instance);
        Assert.Equal(second.Keys.Where(k => k.Account != account), third.Keys.Where(k => k.Account != account));
        Assert.Empty(first.Keys.Intersect(third.Keys));
        Assert.Equal(3, third.Keys.Count(k => k.Account == account));
        Assert.Throws<InvalidOperationException>(() => Credentials.Initialize(original, second, Guid.NewGuid()));
    }

    [Fact]
    public void DatabaseCannotSwitchOperators()
    {
        Assert.Throws<InvalidOperationException>(() => new Ledger(Db, Guid.NewGuid()));
    }

    [Fact]
    public void CannotProvisionSameCredentialAsSubmitterAndSigner()
    {
        var secret = new string('A', 64);
        Assert.Throws<InvalidDataException>(() => new Credentials(new OperatorProfile(instance, [
            new(stage.Account, stage.Role, secret), new(stage.Account, Filer.Role, secret.ToLowerInvariant())])));
    }

    [Fact]
    public void ClosedCasesDoNotReviveAfterReplayingRequestsOrApprovals()
    {
        var req = New();
        var r = service.Stage(stage, req);
        Assert.Equal(Phase.Cancelled, service.Cancel(stage, r.Id).Phase);
        Assert.Equal(Phase.Cancelled, service.Cancel(stage, r.Id).Phase);
        Assert.Throws<FilingError>(() => service.Approve(Filer, r.Id, new(r.Digest, true)));
        Assert.Equal(Phase.Cancelled, service.Stage(stage, req).Phase);
        var next = service.Stage(stage, req with { RequestId = Guid.NewGuid() });
        Assert.NotEqual(r.Digest, next.Digest);
        time.Now = next.Expires;
        Assert.Equal("expired", Assert.Throws<FilingError>(() => service.Approve(Filer, next.Id, new(next.Digest, true))).Message);
        Assert.Equal(Phase.Expired, service.Read(stage, next.Id).Phase);
        Assert.Equal(4, service.Changes(stage, 0).Items.Length);
    }

    [Fact]
    public void StagingRequiresSyntheticDataAndCallerRole()
    {
        Assert.Throws<FilingError>(() => service.Stage(stage, New() with { Synthetic = false }));
        Assert.Throws<FilingError>(() => service.Stage(Filer, New()));
        Assert.Throws<FilingError>(() => service.Stage(stage, New() with { CaseId = default }));
        Assert.Throws<FilingError>(() => service.Stage(stage, New() with { FederalId = Guid.NewGuid() }));
        Assert.Empty(service.Changes(stage, 0).Items);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RestartAfterLostReplyReconcilesWithoutBlindResend(bool delivered)
    {
        var request = New();
        var r = service.Stage(stage, request);
        var authority = new LostReply(delivered);
        service.Approve(Filer, r.Id, new(r.Digest, true));
        Assert.Throws<FilingError>(() => service.Cancel(Filer, r.Id));
        Assert.True(await new Dispatcher(ledger, authority, time).DispatchOneAsync(default));
        Assert.Equal(Phase.Reconciling, service.Read(Filer, r.Id).Phase);
        var fresh = new SubmissionFlow(new Ledger(Db, instance), credentials, time, new Wake());
        Assert.Equal(r.Id, fresh.Stage(stage, request).Id);
        for (int i = 0; i < 7; i++)
        {
            time.Now = time.Now.AddMinutes(1);
            await new Dispatcher(new Ledger(Db, instance), authority, time).DispatchOneAsync(default);
        }
        Assert.Equal(delivered ? Phase.SimulatedAccepted : Phase.NeedsReview, fresh.Read(Filer, r.Id).Phase);
        Assert.Equal(1, authority.Attempts);
        Assert.Throws<FilingError>(() => fresh.Stage(stage, request with { RequestId = Guid.NewGuid() }));
        Assert.Single(fresh.Changes(stage, 0).Items, x => x.Submission.Phase == Phase.Sending);
        if (!delivered)
        {
            var dispatcher = new Dispatcher(new Ledger(Db, instance), authority, time);
            await Assert.ThrowsAsync<FilingError>(() => dispatcher.ReconcileAsync(stage, r.Id, default));
            Assert.Equal(Phase.NeedsReview, (await dispatcher.ReconcileAsync(Filer, r.Id, default)).Phase);
            authority.AcknowledgeLater(r);
            Assert.Equal(Phase.SimulatedAccepted, (await dispatcher.ReconcileAsync(Filer, r.Id, default)).Phase);
            Assert.Equal(Phase.SimulatedAccepted, (await dispatcher.ReconcileAsync(Filer, r.Id, default)).Phase);
            Assert.Equal(1, authority.Attempts);
            Assert.Single(fresh.Changes(stage, 0).Items, x => x.Submission.Phase == Phase.SimulatedAccepted);
        }
    }

    [Fact]
    public async Task MillisecondDeadlineCannotStrandAnUnapprovedSubmission()
    {
        time.Now = time.Now.AddTicks(700);
        var r = service.Stage(stage, New());
        time.Now = DateTimeOffset.FromUnixTimeMilliseconds(r.Expires.ToUnixTimeMilliseconds());
        var authority = new LostReply(false);
        Assert.True(await new Dispatcher(ledger, authority, time).DispatchOneAsync(default));
        Assert.Equal(Phase.Expired, service.Read(stage, r.Id).Phase);
        Assert.Equal(0, authority.Attempts);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UpgradingEditionExpiresUnsentSnapshotsOnly(bool queued)
    {
        var request = New();
        var prior = new Receipt(Guid.NewGuid(), request.CaseId, request.RequestId, 2026, "1040", "US", null,
            "prior-digest", queued ? Phase.Queued : Phase.AwaitingApproval, [Protocol.Filer], queued ? [Protocol.Filer] : [],
            time.Now, time.Now.AddMinutes(30), null, null);
        ledger.Run(tx => tx.Save(new Entry(stage.Account, prior, "old", "old-edition", queued ? time.Now : prior.Expires)));
        var gateway = new LostReply(true);
        if (queued) Assert.True(await new Dispatcher(ledger, gateway, time).DispatchOneAsync(default));
        else Assert.Throws<FilingError>(() => service.Approve(Filer, prior.Id, new(prior.Digest, true)));
        Assert.Equal("edition_changed", service.Read(stage, prior.Id).Reason);
        Assert.Equal(0, gateway.Attempts);
        Assert.Empty(service.Stage(stage, request with { RequestId = Guid.NewGuid() }).Approved);
    }

    [Fact]
    public async Task ConcurrentWorkersAndRepeatedApprovalsHaveOneDurableEffect()
    {
        var request = New();
        var submission = service.Stage(stage, request);
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
            service.Approve(Filer, submission.Id, new(submission.Digest, true)))));
        var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Task.Run(async () =>
            await new Dispatcher(new Ledger(Db, instance), new LocalAuthority(ledger,
                new ConfigurationBuilder().Build()), time).DispatchOneAsync(default))));
        Assert.Single(results, r => r);
        Assert.Equal(new[] { Phase.AwaitingApproval, Phase.Queued, Phase.Sending, Phase.SimulatedAccepted },
            service.Changes(stage, 0).Items.Select(c => c.Submission.Phase));
        var stored = System.Text.Encoding.Latin1.GetString(File.ReadAllBytes(Db));
        Assert.DoesNotContain("1a=50510", stored);
        Assert.DoesNotContain("status=1", stored);
    }

    [Fact]
    public void RecoveryCursorRemainsBoundedAndOrdered()
    {
        for (int i = 0; i < 26; i++) service.Cancel(stage, service.Stage(stage, New()).Id);
        var first = service.Changes(stage, 0);
        var second = service.Changes(stage, first.NextCursor);
        Assert.Equal(50, first.Items.Length);
        Assert.Equal(2, second.Items.Length);
        Assert.True(first.NextCursor < second.Items[0].Cursor);
        Assert.Empty(service.Changes(stage, second.NextCursor).Items);
    }

    public void Dispose() => Directory.Delete(folder, true);
}
