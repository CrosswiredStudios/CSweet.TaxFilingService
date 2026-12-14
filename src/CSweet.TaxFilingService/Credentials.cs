using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CSweet.TaxFiling.Contracts;

namespace CSweet.TaxFilingService;

public sealed record Access(Guid Account, string Role, string Hash);
public sealed record OperatorProfile(Guid Instance, Access[] Keys);
internal sealed record Caller(Guid Account, string Role);
internal sealed class FilingError(int status, string code) : Exception(code)
{
    public int Status { get; } = status;
}

internal sealed class Credentials
{
    private readonly (byte[] Digest, Caller Actor)[] keys;
    public Guid Instance { get; }
    public Credentials(OperatorProfile profile)
    {
        Instance = profile.Instance;
        if (Instance == Guid.Empty || profile.Keys.Length is 0 or > 4096 ||
            profile.Keys.GroupBy(k => k.Hash, StringComparer.OrdinalIgnoreCase).Any(g => g.Count() != 1) ||
            profile.Keys.GroupBy(k => k.Account).Any(g => g.Key == Guid.Empty ||
                !g.Any(k => k.Role == Protocol.Filer) || !g.Any(k => k.Role == Protocol.Stager) ||
                g.DistinctBy(k => k.Role).Count() != g.Count())) throw new InvalidDataException("Invalid operator configuration.");
        keys = profile.Keys.Select(k => k.Hash.Length == 64 && k.Role is Protocol.Stager or Protocol.Filer or Protocol.Spouse
            ? (Convert.FromHexString(k.Hash), new Caller(k.Account, k.Role)) : throw new InvalidDataException()).ToArray();
    }

    public static string Hash(string key) => Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(key)));
    public bool Has(Guid account, string role) => keys.Any(k => k.Actor == new Caller(account, role));

    public Caller Authenticate(HttpRequest request)
    {
        var header = request.Headers.Authorization.ToString();
        if (header.Length != 71 || !header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ||
            !header[7..].All(char.IsAsciiHexDigit) ||
            request.Headers[Protocol.InstanceHeader].ToString() != Instance.ToString("D"))
            throw new FilingError(401, "invalid_credentials");
        var candidate = Convert.FromHexString(Hash(header[7..]));
        Caller? found = null;
        foreach (var key in keys)
            if (CryptographicOperations.FixedTimeEquals(candidate, key.Digest)) found = key.Actor;
        return found ?? throw new FilingError(401, "invalid_credentials");
    }

    public static void Initialize(string folder, OperatorProfile? prior = null, Guid? rotate = null)
    {
        if (prior != null) _ = new Credentials(prior);
        if (rotate.HasValue && prior?.Keys.Any(k => k.Account == rotate) != true)
            throw new InvalidOperationException("Unknown account.");
        var instance = prior?.Instance ?? Guid.NewGuid();
        var account = rotate ?? Guid.NewGuid();
        if (Directory.Exists(folder) || File.Exists(folder)) throw new IOException("Choose an unused directory.");
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(folder);
        else Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        void Save(string file, object data)
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using var output = new FileStream(Path.Combine(folder, file), options);
            JsonSerializer.Serialize(output, data, data.GetType(), JsonSerializerOptions.Web);
        }
        List<Access> keys = prior?.Keys.Where(k => k.Account != rotate).ToList() ?? [];
        foreach (var role in new[] { Protocol.Stager, Protocol.Filer, Protocol.Spouse })
        {
            var key = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            keys.Add(new(account, role, Hash(key)));
            Save(role + ".credential", new { Instance = instance, Account = account, Role = role, Token = key });
        }
        var updated = new OperatorProfile(instance, keys.ToArray());
        _ = new Credentials(updated);
        Save("operator.json", updated);
        Console.WriteLine("Created simulation operator and three client credentials. Distribute each privately. Only operator.json belongs on the server.");
    }
}
