using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace FullHouse.Release;

public record CommandResult(int ExitCode, string Output);
public delegate CommandResult Command(string directory, string[] args, IReadOnlyDictionary<string,string>? environment);
public record ClientProject(string Project, string Tests, string PackageId);
public record TagIdentity(string Sha, string Version, string TagObject);
public record PackageIdentity(string Id, string Version);

public static class ReleaseTools
{
    public const string Manifest = ".github/release/nuget-projects.txt";
    public const string Feed = "https://nuget.pkg.github.com/FullHouseDevelopment/index.json";
    private static readonly Regex Version = new(@"\A(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\z");
    private static readonly Regex Id = new(@"\A[A-Za-z0-9_][A-Za-z0-9_.-]*\z");
    private static readonly Regex Sha = new(@"\A[0-9a-f]{40}\z");

    public static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    public static CommandResult Execute(string directory, string[] args, IReadOnlyDictionary<string,string>? environment = null)
    {
        var start = new ProcessStartInfo(args[0]) { WorkingDirectory = directory, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in args.Skip(1)) start.ArgumentList.Add(arg);
        if (environment is not null)
            foreach (var pair in environment) start.Environment[pair.Key] = pair.Value;
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Unable to start command");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(600_000))
        {
            process.Kill(entireProcessTree: true);
            process.WaitForExit();
            throw new TimeoutException($"Command timed out: {args[0]}");
        }
        Task.WaitAll(stdout, stderr);
        // Output may contain private feed details. Do not echo it in publication logs.
        return new(process.ExitCode, stdout.Result.Trim());
    }

    public static string Checked(Command command, string root, params string[] args)
    {
        var result = command(root, args, null);
        Require(result.ExitCode == 0, $"Command failed ({result.ExitCode}): {args[0]} {args.ElementAtOrDefault(1)}");
        return result.Output;
    }

    public static TagIdentity Resolve(string root, string tag, Command command)
    {
        Require(tag.StartsWith('v') && Version.IsMatch(tag[1..]), "Invalid canonical version tag");
        var obj = Checked(command, root, "git", "rev-parse", "--verify", "refs/tags/" + tag);
        Require(Sha.IsMatch(obj) && Checked(command, root, "git", "cat-file", "-t", obj) == "tag", "Annotated tag required");
        var lines = Checked(command, root, "git", "cat-file", "-p", obj).Split('\n');
        Require(lines.Length >= 2 && lines[0].StartsWith("object ") && lines[1] == "type commit", "Tag must directly reference a commit");
        var sha = lines[0][7..];
        Require(Sha.IsMatch(sha), "Invalid commit identity");
        Checked(command, root, "git", "merge-base", "--is-ancestor", sha, "HEAD");
        return new(sha, tag[1..], obj);
    }

    private static string ProjectPath(string root, string name, params string[] allowed)
    {
        var parts = name.Split('/');
        Require(parts.Length >= 2 && allowed.Contains(parts[0]) && parts.All(p => p.Length > 0 && p != "." && p != "..") &&
            !name.Contains('\\') && !Path.IsPathRooted(name) && name.EndsWith(".csproj", StringComparison.Ordinal), "Invalid project path");
        var current = root;
        foreach (var part in parts)
        {
            current = Path.Combine(current, part);
            Require(!File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint), "Symlinked project path is not permitted");
        }
        Require(File.Exists(current), "Missing project");
        return current;
    }

    public static IReadOnlyList<ClientProject> ReadManifest(string root)
    {
        root = Path.GetFullPath(root);
        var result = new List<ClientProject>();
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var projects = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in File.ReadLines(Path.Combine(root, Manifest)))
        {
            if (string.IsNullOrWhiteSpace(line) || line.StartsWith('#')) continue;
            var fields = line.Split('|');
            Require(fields.Length == 3 && Id.IsMatch(fields[2]), "Invalid manifest row");
            var project = ProjectPath(root, fields[0], "src", "sdk");
            var tests = ProjectPath(root, fields[1], "tests", "sdk");
            Require(!FullHouse.Deployment.ServiceProfile.All().Any(profile => profile.ServerProject == fields[0]), "Server project cannot be packaged as a client");
            Require(project != tests && projects.Add(project) && ids.Add(fields[2]), "Duplicate or self-testing manifest project/package");
            result.Add(new(project, tests, fields[2]));
        }
        Require(result.Count > 0, "No client packages registered; select service_only explicitly");
        return result;
    }

    public static PackageIdentity ReadPackage(string path)
    {
        using var archive = ZipFile.OpenRead(path);
        var specs = archive.Entries.Where(e => e.FullName == e.Name && e.Name.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase)).ToArray();
        Require(specs.Length == 1, "Package must have exactly one root nuspec");
        using var stream = specs[0].Open();
        var meta = XDocument.Load(stream).Root?.Elements().SingleOrDefault(e => e.Name.LocalName == "metadata");
        var id = meta?.Elements().SingleOrDefault(e => e.Name.LocalName == "id")?.Value;
        var version = meta?.Elements().SingleOrDefault(e => e.Name.LocalName == "version")?.Value;
        Require(id is not null && version is not null && Id.IsMatch(id), "Invalid package metadata");
        return new(id!, version!);
    }

    public static void Pack(string root, string output, string version, string sha, Command command)
    {
        Require(Version.IsMatch(version) && Sha.IsMatch(sha), "Invalid package version or commit");
        var entries = ReadManifest(root);
        output = Path.GetFullPath(output, root);
        Directory.CreateDirectory(output);
        Require(!Directory.EnumerateFiles(output, "*.nupkg").Any(), "Output already contains packages");
        foreach (var client in entries)
        {
            using var evidence = new TemporaryDirectory();
            Checked(command, root, "dotnet", "test", client.Tests, "--configuration", "Release", "--logger", "trx", "--results-directory", evidence.Path);
            var counters = Directory.GetFiles(evidence.Path, "*.trx", SearchOption.AllDirectories)
                .Select(p => XDocument.Load(p).Descendants().SingleOrDefault(e => e.Name.LocalName == "Counters")).ToArray();
            Require(counters.Length > 0 && counters.All(c => c is not null && (int?)c.Attribute("failed") == 0)
                && counters.Sum(c => (int?)c?.Attribute("passed") ?? 0) > 0, "No successful client test evidence");
            using var packed = new TemporaryDirectory();
            Checked(command, root, "dotnet", "pack", client.Project, "--configuration", "Release", "--output", packed.Path,
                "-p:PackageVersion=" + version, "-p:RepositoryCommit=" + sha, "-p:ContinuousIntegrationBuild=true");
            var files = Directory.GetFileSystemEntries(packed.Path);
            Require(files.Length == 1 && files[0].EndsWith(".nupkg", StringComparison.Ordinal), "Expected exactly one package");
            Require(ReadPackage(files[0]) == new PackageIdentity(client.PackageId, version), "Package metadata does not match manifest/tag");
            File.Copy(files[0], Path.Combine(output, $"{client.PackageId}.{version}.nupkg"), overwrite: false);
        }
    }

    public static string Digest(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    public static string Inventory(string directory) => string.Concat(Directory.GetFiles(directory)
        .Where(p => Path.GetFileName(p) is not ("SHA256SUMS" or FullHouse.Deployment.ReleaseSignature.Signature)).OrderBy(p => Path.GetFileName(p), StringComparer.Ordinal)
        .Select(p => $"{Digest(p)}  {Path.GetFileName(p)}\n"));

    public static IReadOnlyList<string> Verify(string directory, string repo, string tag, string sha, string obj, string mode, string? publicKey = null)
    {
        Require(tag.StartsWith('v') && Version.IsMatch(tag[1..]) && Sha.IsMatch(sha) && Sha.IsMatch(obj), "Invalid release identity");
        Require(mode is "true" or "false", "Invalid service-only mode");
        var paths = Directory.GetFileSystemEntries(directory);
        Require(paths.All(p => File.Exists(p) && !File.GetAttributes(p).HasFlag(FileAttributes.ReparsePoint)), "Unexpected artifact entry");
        Require(File.ReadAllText(Path.Combine(directory, "release-identity.txt")) ==
            $"tag={tag}\ncommit={sha}\ntag_object={obj}\nservice_only={mode}\n", "Candidate identity mismatch");
        Require(File.ReadAllText(Path.Combine(directory, "SHA256SUMS")) == Inventory(directory), "Candidate checksum or inventory mismatch");
        var service = repo.Split('/')[^1];
        var archive = $"{service}-{tag}-deployment.tar.gz";
        var images = $"{service}-{tag}-images.tar.gz";
        var packages = paths.Where(p => p.EndsWith(".nupkg", StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToArray();
        var expected = new HashSet<string>(packages.Select(p => Path.GetFileName(p)!), StringComparer.Ordinal) { "SHA256SUMS", "release-identity.txt", archive, images, "images.json" };
        var names = FullHouse.Deployment.SdkArtifacts.Find(repo, tag[1..]);
        var portable = paths.Select(p => Path.GetFileName(p)!).Where(name => names?.Contains(name) == true).ToArray();
        if (portable.Length > 0)
        {
            Require(mode == "false", "Service-only release contains client artifacts");
            expected.UnionWith(portable);
            Portable(Execute, directory, "verify", directory, repo, tag[1..]);
        }
        if (publicKey is not null)
        {
            FullHouse.Deployment.ReleaseSignature.Verify(directory, publicKey);
            expected.Add(FullHouse.Deployment.ReleaseSignature.Signature);
        }
        Require(expected.SetEquals(paths.Select(p => Path.GetFileName(p)!)) && new FileInfo(Path.Combine(directory, archive)).Length > 0, "Unexpected or empty deployment artifacts");
        Require(new FileInfo(Path.Combine(directory, images)).Length > 0, "Empty image archive");
        FullHouse.Deployment.DeploymentTools.ValidateImageMetadata(Path.Combine(directory, "images.json"), service, tag);
        Require((packages.Length > 0) == (mode == "false"), "Wrong package count for selected mode");
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in packages)
        {
            var package = ReadPackage(path);
            Require(package.Version == tag[1..] && Path.GetFileName(path) == $"{package.Id}.{package.Version}.nupkg" && ids.Add(package.Id), "Unexpected or duplicate package identity");
        }
        return packages;
    }

    private static void Portable(Command command, string root, string operation, string directory, string repo, string version) =>
        Checked(command, root, "python3", "-I", Path.Combine(AppContext.BaseDirectory, "portable.py"),
            operation, Path.GetFullPath(directory), repo, version);

    public static async Task EnsurePackage(string path, Func<string,Task<byte[]?>> read, Func<string,Task> push)
    {
        var remote = await read(path);
        if (remote is null)
        {
            await push(path);
            remote = await read(path);
        }
        Require(remote is not null && Convert.ToHexStringLower(SHA256.HashData(remote)) == Digest(path), "Published package missing or conflicting; retry original candidate or reconcile explicitly");
    }

    public static async Task Publish(string root, string directory, string repo, string tag, string sha, string obj, string mode,
        Command command, Func<string,Task<byte[]?>> read, Func<string,Task> push, string publicKey)
    {
        var packages = Verify(directory, repo, tag, sha, obj, mode, publicKey);
        void CheckTag()
        {
            using var reference = JsonDocument.Parse(Checked(command, root, "gh", "api", $"repos/{repo}/git/ref/tags/{tag}"));
            var value = reference.RootElement.GetProperty("object");
            Require(value.GetProperty("type").GetString() == "tag" && value.GetProperty("sha").GetString() == obj, "Tag object changed");
            using var target = JsonDocument.Parse(Checked(command, root, "gh", "api", $"repos/{repo}/git/tags/{obj}"));
            value = target.RootElement.GetProperty("object");
            Require(value.GetProperty("type").GetString() == "commit" && value.GetProperty("sha").GetString() == sha, "Tag target changed");
        }
        var names = FullHouse.Deployment.SdkArtifacts.Find(repo, tag[1..]);
        var hasNpm = names is not null && File.Exists(Path.Combine(directory, names.Npm));
        if (Directory.GetFiles(directory).Any(p => names?.Contains(Path.GetFileName(p)) == true))
        {
            using var visibility = JsonDocument.Parse(Checked(command, root, "gh", "api", $"repos/{repo}"));
            Require(visibility.RootElement.GetProperty("private").GetBoolean(), "Private SDK assets require a private repository");
        }
        void Npm(string operation)
        {
            if (hasNpm) Portable(command, root, operation, directory, repo, tag[1..]);
        }
        CheckTag();
        using var releases = JsonDocument.Parse(Checked(command, root, "gh", "api", "--paginate", "--slurp", $"repos/{repo}/releases?per_page=100"));
        var matches = releases.RootElement.EnumerateArray().SelectMany(page => page.EnumerateArray().ToArray())
            .Where(x => x.GetProperty("tag_name").GetString() == tag).ToArray();
        Require(matches.Length <= 1, "Ambiguous existing release");
        if (matches.Length == 1)
        {
            Require(!matches[0].GetProperty("draft").GetBoolean(), "Existing draft release requires explicit reconciliation");
            using var existing = new TemporaryDirectory();
            Checked(command, root, "gh", "release", "download", tag, "--repo", repo, "--pattern", "*", "--dir", existing.Path);
            Verify(existing.Path, repo, tag, sha, obj, mode, publicKey);
            Require(Inventory(existing.Path) == Inventory(directory) && File.ReadAllText(Path.Combine(existing.Path, "SHA256SUMS")) == File.ReadAllText(Path.Combine(directory, "SHA256SUMS")), "Existing release conflicts with candidate");
            foreach (var package in packages)
                await EnsurePackage(package, read, _ => throw new InvalidOperationException("Existing release has missing package"));
            Npm("verify-npm");
            Console.WriteLine("Identical published release exists; no changes");
            return;
        }
        // Read-only checks across all registries before any irreversible push.
        Npm("preflight-npm");
        foreach (var package in packages)
        {
            var remote = await read(package);
            Require(remote is null || Convert.ToHexStringLower(SHA256.HashData(remote)) == Digest(package),
                "Existing NuGet package conflicts with candidate");
        }
        CheckTag();
        foreach (var package in packages) await EnsurePackage(package, read, push);
        CheckTag();
        Npm("publish-npm");
        CheckTag();
        Checked(command, root, ["gh", "release", "create", tag, "--repo", repo, "--verify-tag", "--generate-notes", "--title", tag, "--", ..Directory.GetFiles(directory).Order(StringComparer.Ordinal)]);
    }

    public static async Task<byte[]?> ReadRemotePackage(string path, HttpClient http, string actor, string token)
    {
        async Task<byte[]?> Get(string url)
        {
            var uri = new Uri(url);
            Require(uri.Scheme == "https" && uri.Host == "nuget.pkg.github.com" && uri.Port == 443 && uri.UserInfo.Length == 0, "Unexpected NuGet endpoint");
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(actor + ":" + token)));
            using var response = await http.SendAsync(request);
            if (response.StatusCode == HttpStatusCode.NotFound) return null;
            // GitHub Packages can redirect an authenticated NuGet download to a
            // temporary HTTPS blob URL. Never forward the Basic credential there.
            if (response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Redirect
                or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
            {
                Require(uri.AbsolutePath.EndsWith(".nupkg", StringComparison.OrdinalIgnoreCase),
                    "NuGet service index must not redirect");
                var location = response.Headers.Location;
                Require(location is { IsAbsoluteUri: true } && location.Scheme == "https"
                    && location.Port == 443 && location.UserInfo.Length == 0 && location.Fragment.Length == 0
                    && (location.Host.EndsWith(".blob.core.windows.net", StringComparison.OrdinalIgnoreCase)
                        || location.Host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase)),
                    "Untrusted NuGet package redirect");
                using var downloadRequest = new HttpRequestMessage(HttpMethod.Get, location);
                // Signed redirect URLs authenticate themselves. Do not copy Authorization,
                // or allow arbitrary hosts, downgrade, or a second redirect.
                using var download = await http.SendAsync(downloadRequest);
                download.EnsureSuccessStatusCode();
                return await download.Content.ReadAsByteArrayAsync();
            }
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadAsByteArrayAsync();
        }
        var index = await Get(Feed) ?? throw new InvalidOperationException("NuGet service index unavailable");
        using var json = JsonDocument.Parse(index);
        var bases = json.RootElement.GetProperty("resources").EnumerateArray().Where(r => r.GetProperty("@type").GetString() == "PackageBaseAddress/3.0.0").ToArray();
        Require(bases.Length == 1, "Missing or ambiguous NuGet package endpoint");
        var package = ReadPackage(path);
        var id = package.Id.ToLowerInvariant();
        var version = package.Version.ToLowerInvariant();
        return await Get($"{bases[0].GetProperty("@id").GetString()!.TrimEnd('/')}/{id}/{version}/{id}.{version}.nupkg");
    }

    public static Task PushPackage(string root, string path, string actor, string token, Command command)
    {
        var sdk = Checked(command, root, "dotnet", "--version").Split('-')[0];
        Require(System.Version.TryParse(sdk, out var version) && version >= new System.Version(10,0,300), "NuGet API-key environment support requires .NET SDK 10.0.300+");
        using var temp = new TemporaryDirectory();
        var config = Path.Combine(temp.Path, "NuGet.Config");
        File.WriteAllText(config, $"<configuration><packageSources><clear/><add key=\"fullhouse\" value=\"{Feed}\"/></packageSources></configuration>");
        var environment = new Dictionary<string,string> { ["NUGET_API_KEY"] = token, ["NuGetPackageSourceCredentials_fullhouse"] = $"Username={actor};Password={token};ValidAuthenticationTypes=Basic" };
        var result = command(root, ["dotnet", "nuget", "push", path, "--source", "fullhouse", "--configfile", config, "--no-symbols"], environment);
        // A duplicate/race or partial write is accepted only if subsequent byte verification succeeds.
        Console.WriteLine($"NuGet push completed with exit code {result.ExitCode}; verifying registry contents");
        return Task.CompletedTask;
    }
}

public sealed class TemporaryDirectory : IDisposable
{
    public string Path { get; } = Directory.CreateTempSubdirectory("fullhouse-release-").FullName;
    public void Dispose() => Directory.Delete(Path, recursive: true);
}
