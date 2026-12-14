using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using CSweet.TaxEngine;
using CSweet.TaxFiling.Contracts;
using CSweet.TaxFilingService;

if (args is ["init", var directory])
{
    Credentials.Initialize(directory);
    return;
}
if (args is ["enroll", var profile, var output])
{
    Credentials.Initialize(output, ServiceHost.Profile(profile));
    return;
}
if (args is ["rotate", var existing, var account, var replacement])
{
    Credentials.Initialize(replacement, ServiceHost.Profile(existing), Guid.Parse(account));
    return;
}
if (args.Length != 0) throw new ArgumentException("Expected init, enroll, rotate or no arguments.");
await ServiceHost.Build(WebApplication.CreateBuilder()).RunAsync();

namespace CSweet.TaxFilingService
{
    public static class ServiceHost
    {
        internal static OperatorProfile Profile(string path) =>
            JsonSerializer.Deserialize<OperatorProfile>(File.ReadAllText(path), Strict) ?? throw new InvalidDataException();

        public static WebApplication Build(WebApplicationBuilder builder)
        {
            var cfg = builder.Configuration;
            if (cfg["Filing:Mode"] != Protocol.Simulation) throw new InvalidOperationException("Only SimulationOnly is available.");
            var credentials = new Credentials(Profile(cfg["Filing:Profile"] ?? throw new InvalidOperationException("Missing operator profile.")));
            var database = Path.GetFullPath(cfg["Filing:Database"] ?? throw new InvalidOperationException("Missing database path."));
            bool loopback = cfg.GetValue<bool>("Filing:AllowLoopbackHttp");
            builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
            builder.WebHost.ConfigureKestrel(o =>
            {
                o.AddServerHeader = false;
                o.Limits.MaxRequestBodySize = 160 * 1024;
                o.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(10);
            });
            var services = builder.Services;
            services.AddSingleton(credentials);
            services.AddSingleton(new Ledger(database, credentials.Instance));
            services.AddSingleton(TimeProvider.System);
            services.AddSingleton<SubmissionFlow>();
            services.AddSingleton<Wake>();
            services.AddSingleton<ISimulationAuthority, LocalAuthority>();
            services.AddSingleton<Dispatcher>();
            services.AddHostedService<Pump>();
            services.ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(new JsonStringEnumConverter<Phase>()));
            services.AddRateLimiter(o =>
            {
                o.RejectionStatusCode = 429;
                o.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(ctx =>
                    RateLimitPartition.GetFixedWindowLimiter(ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                    _ => new FixedWindowRateLimiterOptions { Window = TimeSpan.FromMinutes(1), PermitLimit = 240 }));
            });
            var app = builder.Build();
            app.UseRateLimiter();
            app.Use(async (ctx, next) =>
            {
                ctx.Response.Headers.CacheControl = "no-store";
                ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
                try
                {
                    if (ctx.Request.Path == "/health" && ctx.Request.Method == "GET")
                    {
                        await ctx.Response.WriteAsJsonAsync(new { mode = Protocol.Simulation });
                        return;
                    }
                    if (!ctx.Request.IsHttps && !(loopback && ctx.Connection.RemoteIpAddress is { } ip &&
                        IPAddress.IsLoopback(ip) && ctx.Connection.LocalIpAddress is { } local && IPAddress.IsLoopback(local)))
                        throw new FilingError(403, "tls_required");
                    ctx.Items[typeof(Caller)] = credentials.Authenticate(ctx.Request);
                    await next(ctx);
                }
                catch (Exception error) when (!ctx.Response.HasStarted && !ctx.RequestAborted.IsCancellationRequested)
                {
                    var (status, code) = error switch
                    {
                        FilingError e => (e.Status, e.Message),
                        BadHttpRequestException e => (e.StatusCode, "invalid_request"),
                        JsonException or InvalidDataException or OverflowException => (400, "invalid_packet"),
                        _ => (503, "service_unavailable")
                    };
                    if (status == 503) app.Logger.LogError("Operation unavailable ({Category})", error.GetType().Name);
                    ctx.Response.StatusCode = status;
                    await ctx.Response.WriteAsJsonAsync(new Failure(code));
                }
            });
            var api = app.MapGroup(Protocol.Root);
            api.MapGet("/info", () => new ServiceInfo(credentials.Instance, Protocol.Simulation,
                Protocol.Version, Rules.Editions.Select(e => e.Key).ToArray(), Rules.Jurisdictions.ToArray()));
            api.MapGet("/changes", (HttpContext c, long? after, SubmissionFlow flow) => flow.Changes(Actor(c), after ?? 0));
            api.MapGet("/submissions/{id:guid}", (HttpContext c, Guid id, SubmissionFlow flow) => flow.Read(Actor(c), id));
            api.MapPost("/submissions", async (HttpContext c, SubmissionFlow flow) =>
                flow.Stage(Actor(c), await Input<StageRequest>(c)));
            api.MapPost("/submissions/{id:guid}/approve", async (HttpContext c, Guid id, SubmissionFlow flow) =>
                flow.Approve(Actor(c), id, await Input<Approval>(c)));
            api.MapPost("/submissions/{id:guid}/cancel", (HttpContext c, Guid id, SubmissionFlow flow) =>
                flow.Cancel(Actor(c), id));
            api.MapPost("/submissions/{id:guid}/reconcile", (HttpContext c, Guid id, Dispatcher dispatcher) =>
                dispatcher.ReconcileAsync(Actor(c), id, c.RequestAborted));
            return app;
        }

        private static readonly JsonSerializerOptions Strict = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            AllowDuplicateProperties = false, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true, MaxDepth = 8
        };
        private static Caller Actor(HttpContext ctx) => (Caller)ctx.Items[typeof(Caller)]!;
        private static async Task<T> Input<T>(HttpContext ctx)
        {
            if (!ctx.Request.HasJsonContentType()) throw new FilingError(415, "json_required");
            return await JsonSerializer.DeserializeAsync<T>(ctx.Request.Body, Strict, ctx.RequestAborted)
                ?? throw new InvalidDataException();
        }
    }
}
