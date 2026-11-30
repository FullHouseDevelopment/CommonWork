using System.Text.Json;
using System.Text.RegularExpressions;

namespace FullHouse.Deployment;

// Profiles are shipped with the reviewed helper, never read from release assets.
public sealed record ServiceProfile(string Repository, string Role, string Database, string DatabaseUser, string Driver, string? ServerProject)
{
    public static ServiceProfile Load(string repo)
    {
        if (!Regex.IsMatch(repo, @"\A[A-Za-z0-9][A-Za-z0-9_.-]*\z"))
            throw new InvalidDataException("Invalid service name");
        var path = Path.Combine(AppContext.BaseDirectory, "profiles", repo + ".json");
        if (!File.Exists(path)) throw new InvalidDataException("Unknown service");
        var profile = JsonSerializer.Deserialize<ServiceProfile>(File.ReadAllBytes(path),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        if (profile is null || profile.Repository != repo ||
            !Regex.IsMatch(profile.Role ?? "", @"\A[a-z][a-z0-9_-]*\z") || profile.Role == "backup" ||
            !Regex.IsMatch(profile.Database ?? "", @"\A[a-z_][a-z0-9_]*\z") ||
            !Regex.IsMatch(profile.DatabaseUser ?? "", @"\A[a-z_][a-z0-9_]*\z") ||
            profile.Driver is not ("jdbc" or "npgsql"))
            throw new InvalidDataException("Invalid service profile");
        return profile;
    }

    public static IEnumerable<ServiceProfile> All() =>
        Directory.EnumerateFiles(Path.Combine(AppContext.BaseDirectory, "profiles"), "*.json")
            .Select(path => Load(Path.GetFileNameWithoutExtension(path)));
}
