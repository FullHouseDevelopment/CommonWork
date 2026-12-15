using System.Text.Json;

namespace FullHouse.Deployment;

// Trusted, shared artifact naming contract. An unregistered service has no
// portable SDK assets, but remains eligible for its existing release modes.
public sealed record SdkArtifacts(string Wheel, string Source, string Npm)
{
    public static SdkArtifacts? Find(string repository, string version)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "sdk-profiles.json")));
        var key = repository.Contains('/') ? repository : "FullHouseDevelopment/" + repository;
        if (!document.RootElement.TryGetProperty(key, out var profile)) return null;
        var python = profile.GetProperty("python").GetProperty("files");
        var npm = profile.GetProperty("npm").GetProperty("files");
        string Name(JsonElement template) => template.GetString()!.Replace("{version}", version, StringComparison.Ordinal);
        return new(Name(python[0]), Name(python[1]), Name(npm[0]));
    }

    public static SdkArtifacts For(string repository, string version) =>
        Find(repository, version) ?? throw new InvalidDataException("Unknown service package profile");

    public bool Contains(string name) => name == Wheel || name == Source || name == Npm;
}
