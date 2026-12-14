using System.Text.Json;
using CSweet.TaxFiling.Contracts;
using CSweet.TaxFilingService;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;

namespace Filing.Journey.Tests;

internal sealed class SimulationServer : IAsyncDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "filing-" + Guid.NewGuid().ToString("N"));
    private WebApplication? app;
    private readonly List<FilingClient> clients = [];
    public Guid Instance { get; }
    public Guid Account { get; }
    public Uri Origin => new(app!.Urls.Single());
    public SimulationServer()
    {
        Credentials.Initialize(root);
        var profile = JsonSerializer.Deserialize<OperatorProfile>(File.ReadAllText(Path.Combine(root, "operator.json")),
            JsonSerializerOptions.Web)!;
        Instance = profile.Instance;
        Account = profile.Keys[0].Account;
    }

    public async Task Start(bool reject = false)
    {
        if (app != null) await Stop();
        var builder = WebApplication.CreateBuilder(Array.Empty<string>());
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Configuration["Filing:Profile"] = Path.Combine(root, "operator.json");
        builder.Configuration["Filing:Database"] = Path.Combine(root, "ledger.db");
        builder.Configuration["Filing:Mode"] = Protocol.Simulation;
        builder.Configuration["Filing:AllowLoopbackHttp"] = "true";
        builder.Configuration["Filing:SimulateRejection"] = reject.ToString();
        app = ServiceHost.Build(builder);
        await app.StartAsync();
    }

    public FilingClient For(string role, Guid? instance = null)
    {
        var credential = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(Path.Combine(root, role + ".credential")));
        var client = new FilingClient(Origin, instance ?? Instance, credential.GetProperty("token").GetString()!, true);
        clients.Add(client);
        return client;
    }

    public HttpClient Raw()
    {
        var client = new HttpClient { BaseAddress = Origin };
        var credential = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(Path.Combine(root, "stager.credential")));
        client.DefaultRequestHeaders.Authorization = new("Bearer", credential.GetProperty("token").GetString());
        client.DefaultRequestHeaders.Add(Protocol.InstanceHeader, Instance.ToString("D"));
        return client;
    }

    public static async Task<Receipt> Result(FilingClient client, Guid id)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        while (true)
        {
            var result = await client.ReadAsync(id, timeout.Token);
            if (result.Phase is Phase.SimulatedAccepted or Phase.SimulatedRejected) return result;
            await Task.Delay(100, timeout.Token);
        }
    }

    private async Task Stop()
    {
        foreach (var client in clients) client.Dispose();
        clients.Clear();
        if (app == null) return;
        await app.StopAsync();
        await app.DisposeAsync();
        app = null;
    }

    public async ValueTask DisposeAsync()
    {
        await Stop();
        Directory.Delete(root, true);
    }
}
