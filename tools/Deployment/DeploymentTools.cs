using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace FullHouse.Deployment;

public static class DeploymentTools
{
    private static readonly string[] Keys = ["PGHOST", "PGPORT", "PGDATABASE", "PGUSER", "PGPASSWORD", "PGSSLMODE"];
    private static bool Matches(string value, string pattern) => Regex.IsMatch(value, @"\A(?:" + pattern + @")\z");
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
    }
    private static string Role(string repo) => ServiceProfile.Load(repo).Role;

    public static string[] DatabaseConnection(string repo, string path)
    {
        var profile = ServiceProfile.Load(repo);
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in File.ReadLines(path))
        {
            var delimiter = line.IndexOf('=');
            Require(delimiter > 0, "Invalid database configuration");
            var key = line[..delimiter];
            Require(Keys.Contains(key) && values.TryAdd(key, line[(delimiter + 1)..]), "Invalid database configuration");
        }
        Require(values.Count == Keys.Length, "Missing database configuration");
        var host = values["PGHOST"];
        var port = values["PGPORT"];
        var database = values["PGDATABASE"];
        var user = values["PGUSER"];
        var password = values["PGPASSWORD"];
        var ssl = values["PGSSLMODE"];
        Require(Matches(host, "[A-Za-z0-9][A-Za-z0-9.-]*") &&
            Matches(port, "[1-9][0-9]{0,4}") && int.TryParse(port, out var number) && number <= 65535 &&
            database == profile.Database &&
            user == profile.DatabaseUser && Matches(password, "[0-9a-fA-F]{32,}") &&
            (ssl is "require" or "disable"), "Unsupported database connection values");
        return profile.Driver == "jdbc"
            ? [$"jdbc:postgresql://{host}:{port}/{database}?sslmode={ssl}", user, password]
            : [$"Host={host};Port={port};Database={database};Username={user};Password={password};SSL Mode={char.ToUpperInvariant(ssl[0])}{ssl[1..]}"];
    }

    public static void ValidateImageMetadata(string path, string repo, string tag)
    {
        var role = Role(repo);
        using var document = JsonDocument.Parse(File.ReadAllBytes(path));
        var root = document.RootElement;
        Require(root.ValueKind == JsonValueKind.Object &&
            root.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).SequenceEqual(new[] { "images", "platform", "tag" }) &&
            root.GetProperty("tag").GetString() == tag && root.GetProperty("platform").GetString() == "linux/amd64", "Wrong image identity");
        var images = root.GetProperty("images").EnumerateObject().ToArray();
        Require(images.Length == 2 && images.Select(p => p.Name).ToHashSet(StringComparer.Ordinal).SetEquals(new[] { role, "backup" }) &&
            images.All(p => p.Value.ValueKind == JsonValueKind.String && Matches(p.Value.GetString()!, "sha256:[0-9a-f]{64}")), "Invalid image roles or IDs");
    }

    private static string Digest(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    // The promotion sender and rehearsal use the same explicit allowlist.
    // The complete signed inventory travels with only the deployment assets.
    public static void WriteBundle(Stream output, string directory, string repo, string tag)
    {
        Require(Matches(repo, "[A-Za-z0-9][A-Za-z0-9_.-]*") &&
            Matches(tag, @"v(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)"), "Invalid bundle identity");
        string[] names = [ReleaseSignature.Manifest, ReleaseSignature.Signature, "release-identity.txt", "images.json",
            $"{repo}-{tag}-deployment.tar.gz", $"{repo}-{tag}-images.tar.gz"];
        using var writer = new TarWriter(output, TarEntryFormat.Pax, leaveOpen: true);
        foreach (var name in names)
        {
            var path = Path.Combine(directory, name);
            Require(File.Exists(path) && !File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint), "Missing or unsafe bundle asset");
            using var input = File.OpenRead(path);
            writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = input });
        }
    }

    public static void VerifyBundle(string bundle, string destination, string repo, string tag, string sha, string tagObject, string publicKey)
    {
        var profile = ServiceProfile.Load(repo);
        Require(Matches(tag, @"v(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)") &&
            Matches(sha, "[0-9a-f]{40}") && Matches(tagObject, "[0-9a-f]{40}"), "Invalid selected release identity");
        Require(Directory.Exists(destination) && !File.GetAttributes(destination).HasFlag(FileAttributes.ReparsePoint) &&
            !Directory.EnumerateFileSystemEntries(destination).Any(), "Destination must be a fresh empty directory");
        var deployment = $"{repo}-{tag}-deployment.tar.gz";
        var images = $"{repo}-{tag}-images.tar.gz";
        var assets = new HashSet<string>(StringComparer.Ordinal) { deployment, images, "images.json", "release-identity.txt" };
        using (var input = File.OpenRead(bundle))
            Extract(input, destination, repo, new HashSet<string>(assets, StringComparer.Ordinal) { ReleaseSignature.Manifest, ReleaseSignature.Signature });
        ReleaseSignature.Verify(destination, publicKey);
        var checksums = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in File.ReadLines(Path.Combine(destination, "SHA256SUMS")))
        {
            var match = Regex.Match(line, @"\A([0-9a-f]{64})  ([A-Za-z0-9_.-]+)\z");
            Require(match.Success && checksums.TryAdd(match.Groups[2].Value, match.Groups[1].Value), "Malformed or duplicate checksum");
        }
        var identity = File.ReadAllText(Path.Combine(destination, "release-identity.txt"));
        var prefix = $"tag={tag}\ncommit={sha}\ntag_object={tagObject}\nservice_only=";
        Require(identity == prefix + "true\n" || identity == prefix + "false\n", "Wrong release identity");
        // The sender verifies the complete release, but transfers only deployment files.
        var additional = checksums.Keys.Except(assets, StringComparer.Ordinal).ToArray();
        var sdk = SdkArtifacts.Find(repo, tag[1..]);
        var nuget = additional.Where(n => n.EndsWith(".nupkg", StringComparison.Ordinal)).ToArray();
        var packageSuffix = "." + tag[1..] + ".nupkg";
        var serviceOnly = identity == prefix + "true\n";
        Require(additional.All(n => nuget.Contains(n) || sdk?.Contains(n) == true) &&
            nuget.All(n => n.EndsWith(packageSuffix, StringComparison.Ordinal) &&
                Matches(n[..^packageSuffix.Length], "[A-Za-z0-9_][A-Za-z0-9_.-]*")) &&
            nuget.Distinct(StringComparer.OrdinalIgnoreCase).Count() == nuget.Length &&
            (sdk is null || additional.Contains(sdk.Wheel) == additional.Contains(sdk.Source)) &&
            (serviceOnly ? additional.Length == 0 : nuget.Length > 0), "Unexpected checksum inventory");
        foreach (var asset in assets)
        {
            var path = Path.Combine(destination, asset);
            Require(new FileInfo(path).Length > 0 && checksums.TryGetValue(asset, out var expected) && Digest(path) == expected, "Release asset checksum mismatch");
        }
        ValidateImageMetadata(Path.Combine(destination, "images.json"), repo, tag);
        using var archive = File.OpenRead(Path.Combine(destination, deployment));
        using var gzip = new GZipStream(archive, CompressionMode.Decompress);
        Extract(gzip, destination, repo, null, profile);
        Require(Directory.Exists(Path.Combine(destination, repo)), "Deployment archive root missing");
    }

    // Copy regular bytes only, without applying archive modes, ownership or links.
    private static void Extract(Stream input, string destination, string repo, HashSet<string>? allowed, ServiceProfile? profile = null)
    {
        using var reader = new TarReader(input, leaveOpen: true);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        TarEntry? entry;
        while ((entry = reader.GetNextEntry(copyData: false)) is not null)
        {
            if (entry.EntryType == TarEntryType.GlobalExtendedAttributes) continue;
            var directory = entry.EntryType == TarEntryType.Directory;
            var regular = entry.EntryType is TarEntryType.RegularFile or TarEntryType.V7RegularFile;
            Require(directory || regular, "Non-regular archive member");
            var name = directory ? entry.Name.TrimEnd('/') : entry.Name;
            var parts = name.Split('/');
            Require(parts.All(p => p.Length > 0 && p != "." && p != ".." && !p.Contains('\\') && !p.Contains(':')) &&
                !Path.IsPathRooted(name) && seen.Add(name), "Unsafe or duplicate archive path");
            if (allowed is not null) Require(regular && allowed.Contains(name), "Unexpected bundle file");
            else Require(parts[0] == repo && (directory || parts.Length > 1) &&
                (parts.Length == 1 || profile!.AllowsArchivePath(string.Join("/", parts.Skip(1)), directory)), "Unexpected deployment archive path");
            var target = Path.Combine(destination, Path.Combine(parts));
            if (directory) Directory.CreateDirectory(target);
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                entry.DataStream?.CopyTo(output);
            }
        }
        if (allowed is not null) Require(seen.SetEquals(allowed), "Missing bundle assets");
    }
}
