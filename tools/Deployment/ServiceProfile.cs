using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace FullHouse.Deployment;

// All fields consumed by the host or CI are validated before use.
// These profiles belong to the trusted tool installation, not the release bundle.
public sealed record ServiceProfile(
    string Repository, string Role, string Database, string Driver, string Service,
    string Project, int HostPort, string PublicUrl, string HealthPath, string HealthKind,
    string Compose, string NetworkKey, string[] ArchivePaths, string? ServerProject,
    string ImagePrefix, string BackupPrefix, string StartMode, int WaitSeconds,
    string Network, string PortEnvironment, string NetworkEnvironment, string? OriginEnvironment,
    string DatabaseUser, string? ConnectionEnvironment, string? EnvFileEnvironment,
    string? IssuerEnvironment, string? Issuer, string? HealthIssuer)
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    private static bool Matches(string? value, string pattern) =>
        value is not null && Regex.IsMatch(value, @"\A(?:" + pattern + @")\z");
    private static bool Slug(string? value) => Matches(value, "[a-z][a-z0-9-]*");
    private static bool DatabaseName(string? value) => Matches(value, "[a-z_][a-z0-9_]*");
    private static bool Env(string? value, string suffix) => Matches(value, "[A-Z][A-Z0-9_]*_" + suffix);
    private static bool PathName(string? value) =>
        value is not null && value.Split('/').All(part =>
            part is not ("." or "..") && Matches(part, "[A-Za-z0-9_.-]+"));
    private static bool HttpsOrigin(string? value) =>
        value is not null && Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        uri.Scheme == "https" && uri.HostNameType == UriHostNameType.Dns &&
        uri.IsDefaultPort && uri.UserInfo.Length == 0 && uri.Query.Length == 0 &&
        uri.Fragment.Length == 0 && value == "https://" + uri.IdnHost;
    private static bool HttpsIssuer(string? value) =>
        value is not null && Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        HttpsOrigin(uri.GetLeftPart(UriPartial.Authority)) &&
        uri.Query.Length == 0 && uri.Fragment.Length == 0 && uri.UserInfo.Length == 0 &&
        uri.AbsolutePath != "/" && value == uri.AbsoluteUri;

    public static ServiceProfile Parse(string repo, string json)
    {
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Object ||
            document.RootElement.EnumerateObject().Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() !=
            document.RootElement.EnumerateObject().Count())
            throw new InvalidDataException("Invalid or duplicate profile fields");
        var profile = JsonSerializer.Deserialize<ServiceProfile>(json, Options);
        if (profile is null || !Matches(repo, "[A-Za-z0-9][A-Za-z0-9_.-]*") ||
            profile.Repository != repo || !Slug(profile.Role) || profile.Role == "backup" ||
            !DatabaseName(profile.Database) || !DatabaseName(profile.DatabaseUser) ||
            !Slug(profile.Service) || !Slug(profile.Project) || profile.HostPort is < 1024 or > 65535 ||
            !HttpsOrigin(profile.PublicUrl) || !Matches(profile.HealthPath, "/[A-Za-z0-9_./-]+") ||
            !PathName(profile.HealthPath[1..]) || !PathName(profile.Compose) || !Slug(profile.NetworkKey) ||
            profile.ArchivePaths is null || profile.ArchivePaths.Length == 0 ||
            profile.ArchivePaths.Any(p => !PathName(p) || p is ".env" or "deploy.override.yml") ||
            profile.ArchivePaths.Distinct(StringComparer.Ordinal).Count() != profile.ArchivePaths.Length ||
            !profile.ArchivePaths.Contains(profile.Compose, StringComparer.Ordinal) ||
            (profile.ServerProject is not null && (!PathName(profile.ServerProject) || !profile.ServerProject.EndsWith(".csproj", StringComparison.Ordinal))) ||
            !Slug(profile.ImagePrefix) || !Slug(profile.BackupPrefix) || profile.ImagePrefix == profile.BackupPrefix ||
            profile.WaitSeconds is < 1 or > 300 || !Slug(profile.Network) ||
            !Env(profile.PortEnvironment, "PORT") || !Env(profile.NetworkEnvironment, "NETWORK"))
            throw new InvalidDataException("Invalid service profile");
        var keycloak = profile is { Driver: "jdbc", StartMode: "keycloak", HealthKind: "oidc" } &&
            Env(profile.OriginEnvironment, "ORIGIN") && HttpsIssuer(profile.HealthIssuer) &&
            profile.HealthIssuer!.StartsWith(profile.PublicUrl + "/", StringComparison.Ordinal) &&
            profile.HealthPath == profile.HealthIssuer[profile.PublicUrl.Length..] + "/.well-known/openid-configuration" &&
            profile.ArchivePaths.Contains("compose.bootstrap.yml") && profile.ArchivePaths.Contains("keycloak") &&
            profile.ConnectionEnvironment is null && profile.EnvFileEnvironment is null &&
            profile.IssuerEnvironment is null && profile.Issuer is null;
        var migrate = profile is { Driver: "npgsql", StartMode: "migrate", HealthKind: "status" } &&
            Matches(profile.ConnectionEnvironment, "ConnectionStrings__[A-Za-z][A-Za-z0-9_]*") &&
            Env(profile.EnvFileEnvironment, "ENV_FILE") &&
            Matches(profile.IssuerEnvironment, "[A-Za-z][A-Za-z0-9]*__Issuer") && HttpsIssuer(profile.Issuer) &&
            profile.OriginEnvironment is null && profile.HealthIssuer is null && profile.ServerProject is not null;
        if (!keycloak && !migrate) throw new InvalidDataException("Incompatible service strategies");
        return profile;
    }

    public static ServiceProfile Load(string repo)
    {
        if (!Matches(repo, "[A-Za-z0-9][A-Za-z0-9_.-]*")) throw new InvalidDataException("Invalid service name");
        var path = Path.Combine(AppContext.BaseDirectory, "profiles", repo + ".json");
        if (!File.Exists(path)) throw new InvalidDataException("Unknown service");
        return Parse(repo, File.ReadAllText(path));
    }

    public string ToJson() => JsonSerializer.Serialize(this, Options);

    public bool AllowsArchivePath(string relative, bool directory) =>
        ArchivePaths.Any(path => relative == path || relative.StartsWith(path + "/", StringComparison.Ordinal) ||
            (directory && path.StartsWith(relative + "/", StringComparison.Ordinal)));

    public void ValidateHealth(string json, string? tag = null, string? sha = null)
    {
        using var document = JsonDocument.Parse(json);
        var health = document.RootElement;
        var valid = HealthKind == "oidc"
            ? health.TryGetProperty("issuer", out var issuer) && issuer.GetString() == HealthIssuer &&
              health.TryGetProperty("jwks_uri", out var jwks) &&
              jwks.GetString()?.StartsWith(PublicUrl + "/", StringComparison.Ordinal) == true
            : health.TryGetProperty("status", out var status) && status.GetString() == "ok";
        if (HealthKind == "status" && (tag is not null || sha is not null))
            valid = valid && Matches(tag, @"v(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)") && Matches(sha, "[0-9a-f]{40}") &&
                health.TryGetProperty("tag", out var actualTag) && actualTag.GetString() == tag &&
                health.TryGetProperty("commit", out var actualCommit) && actualCommit.GetString() == sha;
        if (!valid) throw new InvalidDataException("Service health verification failed");
    }

    public static IEnumerable<ServiceProfile> All() =>
        Directory.EnumerateFiles(Path.Combine(AppContext.BaseDirectory, "profiles"), "*.json")
            .Select(path => Load(Path.GetFileNameWithoutExtension(path)));
}
