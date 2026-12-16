using System.Security.Cryptography;
using System.Formats.Tar;
using System.Text.Json;
using FullHouse.Deployment;
using System.IO.Compression;
using FullHouse.Release;

namespace FullHouse.Release.Tests;

[TestFixture("FullHouse.Auth", "keycloak"), TestFixture("FullHouse.Billing", "billing"), Category("UnitTest")]
public sealed class ReleaseToolsTests(string service, string role)
{
    private const string Sha = "1111111111111111111111111111111111111111";
    private const string Obj = "2222222222222222222222222222222222222222";
    private const string Tag = "v1.2.3";
    private string Repo => "FullHouseDevelopment/" + service;

    private static void Write(string root, string name, string content)
    {
        var path = Path.Combine(root, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private static string Package(string root, string id = "FullHouse.Auth", string version = "1.2.3", string? name = null)
    {
        var path = Path.Combine(root, name ?? $"{id}.{version}.nupkg");
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        using var writer = new StreamWriter(archive.CreateEntry("package.nuspec").Open());
        writer.Write($"<package><metadata><id>{id}</id><version>{version}</version></metadata></package>");
        return path;
    }

    private string Candidate(string root, bool serviceOnly)
    {
        Write(root, $"{service}-v1.2.3-deployment.tar.gz", "archive");
        Write(root, $"{service}-v1.2.3-images.tar.gz", "images");
        Write(root, "images.json", System.Text.Json.JsonSerializer.Serialize(new { tag = Tag, platform = "linux/amd64", images = new Dictionary<string,string> { [role] = "sha256:" + new string('b',64), ["backup"] = "sha256:" + new string('c',64) } }));
        Write(root, "release-identity.txt", $"tag={Tag}\ncommit={Sha}\ntag_object={Obj}\nservice_only={serviceOnly.ToString().ToLowerInvariant()}\n");
        if (!serviceOnly) Package(root);
        Write(root, "SHA256SUMS", ReleaseTools.Inventory(root));
        return root;
    }

    [Test]
    public void ManifestSupportsUnprefixedIdsAndRejectsInvalidRows()
    {
        using var temp = new TemporaryDirectory();
        Write(temp.Path, "src/client/client.csproj", "");
        Write(temp.Path, "tests/unit/unit.csproj", "");
        const string row = "src/client/client.csproj|tests/unit/unit.csproj|FullHouse.Auth";
        Write(temp.Path, ReleaseTools.Manifest, row);
        Assert.That(ReleaseTools.ReadManifest(temp.Path).Single().PackageId, Is.EqualTo("FullHouse.Auth"));
        foreach (var bad in new[] { "", row + "|", row + "\n" + row, row + "\n" + row.Replace("FullHouse.Auth", "fullhouse.auth"), row.Replace("src/", "../src/"), row.Replace("tests/unit/unit.csproj", "src/client/client.csproj") })
        {
            Write(temp.Path, ReleaseTools.Manifest, bad);
            Assert.That(() => ReleaseTools.ReadManifest(temp.Path), Throws.Exception);
        }
    }

    [Test]
    public void RejectsServerAndSymlinkProjects()
    {
        using var temp = new TemporaryDirectory();
        Write(temp.Path, "src/FullHouse.Billing/FullHouse.Billing.csproj", "");
        Write(temp.Path, "tests/unit/unit.csproj", "");
        Write(temp.Path, ReleaseTools.Manifest, "src/FullHouse.Billing/FullHouse.Billing.csproj|tests/unit/unit.csproj|Client");
        Assert.That(() => ReleaseTools.ReadManifest(temp.Path), Throws.InvalidOperationException);
        if (OperatingSystem.IsWindows()) return;
        using var other = new TemporaryDirectory();
        Write(other.Path, "client.csproj", "");
        Directory.CreateDirectory(Path.Combine(temp.Path, "src/client"));
        File.CreateSymbolicLink(Path.Combine(temp.Path, "src/client/client.csproj"), Path.Combine(other.Path, "client.csproj"));
        Write(temp.Path, ReleaseTools.Manifest, "src/client/client.csproj|tests/unit/unit.csproj|Client");
        Assert.That(() => ReleaseTools.ReadManifest(temp.Path), Throws.InvalidOperationException);
    }

    [TestCase("v01.2.3", "tag", 0)]
    [TestCase(Tag, "commit", 0)]
    [TestCase(Tag, "tag", 1)]
    public void InvalidTagsAreRejected(string tag, string type, int ancestryExit)
    {
        Command command = (_, args, _) => args[1] switch
        {
            "rev-parse" => new(0, Obj),
            "cat-file" when args[2] == "-t" => new(0, type),
            "cat-file" => new(0, $"object {Sha}\ntype commit\n"),
            "merge-base" => new(ancestryExit, ""),
            _ => throw new InvalidOperationException()
        };
        Assert.That(() => ReleaseTools.Resolve(".", tag, command), Throws.InvalidOperationException);
    }

    [Test]
    public void ResolvesAnnotatedCommit()
    {
        Command command = (_, args, _) => args[1] switch
        {
            "rev-parse" => new(0, Obj), "cat-file" when args[2] == "-t" => new(0, "tag"),
            "cat-file" => new(0, $"object {Sha}\ntype commit\n"), "merge-base" => new(0, ""),
            _ => throw new InvalidOperationException()
        };
        Assert.That(ReleaseTools.Resolve(".", Tag, command), Is.EqualTo(new TagIdentity(Sha, "1.2.3", Obj)));
    }

    [TestCase(true)]
    [TestCase(false)]
    public void CandidateModeAndIntegrityAreChecked(bool serviceOnly)
    {
        using var temp = new TemporaryDirectory();
        var path = Candidate(temp.Path, serviceOnly);
        var mode = serviceOnly ? "true" : "false";
        Assert.That(ReleaseTools.Verify(path, Repo, Tag, Sha, Obj, mode), Has.Count.EqualTo(serviceOnly ? 0 : 1));
        Assert.That(() => ReleaseTools.Verify(path, Repo, Tag, Sha, Sha, mode), Throws.InvalidOperationException);
        Write(path, "unexpected", "unexpected");
        Assert.That(() => ReleaseTools.Verify(path, Repo, Tag, Sha, Obj, mode), Throws.InvalidOperationException);
        Write(path, "SHA256SUMS", ReleaseTools.Inventory(path));
        Assert.That(() => ReleaseTools.Verify(path, Repo, Tag, Sha, Obj, mode), Throws.InvalidOperationException);
    }

    [Test]
    public void PackageMetadataMustMatchSelectedVersion()
    {
        using var temp = new TemporaryDirectory();
        Candidate(temp.Path, false);
        var name = "FullHouse.Auth.1.2.3.nupkg";
        File.Delete(Path.Combine(temp.Path, name));
        Package(temp.Path, version: "2.0.0", name: name);
        Write(temp.Path, "SHA256SUMS", ReleaseTools.Inventory(temp.Path));
        Assert.That(() => ReleaseTools.Verify(temp.Path, Repo, Tag, Sha, Obj, "false"), Throws.InvalidOperationException);
    }

    [Test]
    public async Task IdenticalPackageIsReusedAndConflictFails()
    {
        using var temp = new TemporaryDirectory();
        var package = Package(temp.Path);
        var bytes = File.ReadAllBytes(package);
        var pushes = 0;
        Task Push(string _) { pushes++; return Task.CompletedTask; }
        await ReleaseTools.EnsurePackage(package, _ => Task.FromResult<byte[]?>(bytes), Push);
        Assert.That(pushes, Is.Zero);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await ReleaseTools.EnsurePackage(package, _ => Task.FromResult<byte[]?>([0]), Push));
        var reads = 0;
        await ReleaseTools.EnsurePackage(package, _ => Task.FromResult<byte[]?>(++reads == 1 ? null : bytes), Push);
        Assert.That(pushes, Is.EqualTo(1));
    }

    private sealed class NuGetHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }

    [Test]
    public async Task NuGetReadFollowsTrustedHttpsBlobRedirectWithoutForwardingCredentials()
    {
        using var root = new TemporaryDirectory();
        var package = Package(root.Path, "FullHouse.Billing", "1.2.3");
        var expected = File.ReadAllBytes(package);
        var calls = 0;
        using var handler = new NuGetHandler(request =>
        {
            calls++;
            if (calls == 1)
            {
                Assert.That(request.RequestUri!.AbsoluteUri, Is.EqualTo(ReleaseTools.Feed));
                Assert.That(request.Headers.Authorization?.Scheme, Is.EqualTo("Basic"));
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK) {
                    Content = new StringContent("""{"resources":[{"@type":"PackageBaseAddress/3.0.0","@id":"https://nuget.pkg.github.com/FullHouseDevelopment/download"}]}""")
                };
            }
            if (calls == 2)
            {
                Assert.That(request.RequestUri!.AbsoluteUri, Is.EqualTo("https://nuget.pkg.github.com/FullHouseDevelopment/download/fullhouse.billing/1.2.3/fullhouse.billing.1.2.3.nupkg"));
                Assert.That(request.Headers.Authorization?.Scheme, Is.EqualTo("Basic"));
                return new HttpResponseMessage(System.Net.HttpStatusCode.Redirect) {
                    Headers = { Location = new Uri("https://packages.blob.core.windows.net/signed/package.nupkg?sig=temporary") }
                };
            }
            Assert.That(calls, Is.EqualTo(3), "Only one redirect is permitted");
            Assert.That(request.RequestUri!.Host, Is.EqualTo("packages.blob.core.windows.net"));
            Assert.That(request.Headers.Authorization, Is.Null, "Never forward the GitHub token to blob storage");
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new ByteArrayContent(expected) };
        });
        using var client = new HttpClient(handler);
        var actual = await ReleaseTools.ReadRemotePackage(package, client, "actor", "secret");
        Assert.That(actual, Is.EqualTo(expected));
        Assert.That(calls, Is.EqualTo(3));
    }

    [TestCase("http://packages.blob.core.windows.net/package.nupkg")]
    [TestCase("https://attacker.example/package.nupkg")]
    [TestCase("https://nuget.pkg.github.com.attacker.example/package.nupkg")]
    [TestCase("https://127.0.0.1/package.nupkg")]
    [TestCase("https://user:password@packages.blob.core.windows.net/package.nupkg")]
    public async Task NuGetReadRejectsUntrustedRedirectWithoutSendingCredentials(string redirect)
    {
        using var root = new TemporaryDirectory();
        var package = Package(root.Path, "FullHouse.Billing", "1.2.3");
        var calls = 0;
        using var handler = new NuGetHandler(request =>
        {
            calls++;
            if (calls == 1) return new HttpResponseMessage(System.Net.HttpStatusCode.OK) {
                Content = new StringContent("""{"resources":[{"@type":"PackageBaseAddress/3.0.0","@id":"https://nuget.pkg.github.com/FullHouseDevelopment/download"}]}""")
            };
            Assert.That(calls, Is.EqualTo(2), "Untrusted redirects must not be followed");
            return new HttpResponseMessage(System.Net.HttpStatusCode.Redirect) {
                Headers = { Location = new Uri(redirect) }
            };
        });
        using var client = new HttpClient(handler);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await ReleaseTools.ReadRemotePackage(package, client, "actor", "secret"));
        Assert.That(calls, Is.EqualTo(2));
    }

    [Test]
    public void UnregisteredPortableSdkProfileDoesNotBreakLegacyInventory()
    {
        Assert.That(SdkArtifacts.Find("FullHouseDevelopment/Future.Service", "1.2.3"), Is.Null);
        Assert.That(() => SdkArtifacts.For("Future.Service", "1.2.3"), Throws.TypeOf<InvalidDataException>());
    }

    [TestCase("npm-denied")]
    [TestCase("nuget-conflict")]
    [TestCase("success")]
    public async Task PublicationPreflightsAllRegistriesBeforeAnyWrite(string scenario)
    {
        if (!OperatingSystem.IsLinux()) Assert.Ignore("Portable release tools run on Linux");
        using var candidate = new TemporaryDirectory();
        using var keys = new TemporaryDirectory();
        using var rsa = RSA.Create(3072);
        Candidate(candidate.Path, false);
        var name = service == "FullHouse.Auth" ? "auth" : "billing";
        var metadata = JsonSerializer.SerializeToUtf8Bytes(new {
            name = $"@fullhousedevelopment/{name}", version = "1.2.3",
            publishConfig = new { registry = "https://npm.pkg.github.com", access = "restricted" },
            repository = new { type = "git", url = $"git+https://github.com/{Repo}.git", directory = "sdk/typescript" }
        });
        using (var file = File.Create(Path.Combine(candidate.Path, $"fullhousedevelopment-{name}-1.2.3.tgz")))
        using (var gzip = new GZipStream(file, CompressionMode.Compress))
        using (var writer = new TarWriter(gzip, TarEntryFormat.Ustar))
        using (var data = new MemoryStream(metadata))
            writer.WriteEntry(new UstarTarEntry(TarEntryType.RegularFile, "package/package.json") { DataStream = data });
        Write(candidate.Path, "SHA256SUMS", ReleaseTools.Inventory(candidate.Path));
        var privateKey = Path.Combine(keys.Path, "private.pem");
        var publicKey = Path.Combine(keys.Path, "public.pem");
        File.WriteAllText(privateKey, rsa.ExportPkcs8PrivateKeyPem());
        ReleaseSignature.Sign(candidate.Path, privateKey, publicKey);
        var events = new List<string>();
        Command command = (_, args, _) =>
        {
            if (args[0] == "python3")
            {
                events.Add(args[3]);
                return new(args[3] == "preflight-npm" && scenario == "npm-denied" ? 1 : 0, "");
            }
            if (args[1] == "api" && args[^1].Contains("/git/ref/"))
                return new(0, JsonSerializer.Serialize(new { @object = new { type = "tag", sha = Obj } }));
            if (args[1] == "api" && args[^1].Contains("/git/tags/"))
                return new(0, JsonSerializer.Serialize(new { @object = new { type = "commit", sha = Sha } }));
            if (args[1] == "api" && args[^1].Contains("/releases?")) return new(0, "[[]]");
            if (args[1] == "api" && args[^1] == "repos/" + Repo) return new(0, "{\"private\":true}");
            if (args[1] == "release" && args[2] == "create")
            {
                events.Add("release");
                return new(0, "");
            }
            throw new AssertionException("Unexpected publisher command");
        };
        byte[]? remote = scenario == "nuget-conflict" ? [0] : null;
        Task<byte[]?> Read(string path) { events.Add("read-nuget"); return Task.FromResult(remote); }
        Task Push(string path) { events.Add("push-nuget"); remote = File.ReadAllBytes(path); return Task.CompletedTask; }
        Task Publish() => ReleaseTools.Publish(candidate.Path, candidate.Path, Repo, Tag, Sha, Obj, "false",
            command, Read, Push, publicKey);
        if (scenario == "success")
        {
            await Publish();
            Assert.That(events, Is.EqualTo(new[] { "preflight-npm", "read-nuget", "read-nuget",
                "push-nuget", "read-nuget", "publish-npm", "release" }));
        }
        else
        {
            await Assert.ThrowsAsync<InvalidOperationException>(async () => await Publish());
            Assert.That(events, Is.EqualTo(scenario == "npm-denied"
                ? new[] { "preflight-npm" } : new[] { "preflight-npm", "read-nuget" }));
        }
    }

    [TestCase("failed")]
    [TestCase("empty")]
    [TestCase("wrong")]
    [TestCase("missing")]
    public void InvalidPackEvidenceFails(string failure)
    {
        using var temp = new TemporaryDirectory();
        Write(temp.Path, "src/client/client.csproj", "");
        Write(temp.Path, "tests/unit/unit.csproj", "");
        Write(temp.Path, ReleaseTools.Manifest, "src/client/client.csproj|tests/unit/unit.csproj|Client");
        Command command = (_, args, _) =>
        {
            if (args[1] == "test")
            {
                if (failure == "failed") return new(1, "");
                if (failure != "empty") Write(args[Array.IndexOf(args, "--results-directory") + 1], "tests.trx", "<TestRun><Counters passed=\"1\" failed=\"0\"/></TestRun>");
            }
            if (args[1] == "pack" && failure == "wrong") Package(args[Array.IndexOf(args, "--output") + 1], "Wrong");
            return new(0, "");
        };
        Assert.That(() => ReleaseTools.Pack(temp.Path, Path.Combine(temp.Path, "out"), "1.2.3", Sha, command), Throws.InvalidOperationException);
    }

    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(false, false)]
    public async Task ExistingReleaseIsNeverReplaced(bool draft, bool conflict)
    {
        using var temp = new TemporaryDirectory();
        using var keys = new TemporaryDirectory();
        using var rsa = RSA.Create(3072);
        var privateKey = Path.Combine(keys.Path, "private.pem");
        var publicKey = Path.Combine(keys.Path, "public.pem");
        File.WriteAllText(privateKey, rsa.ExportPkcs8PrivateKeyPem());
        Candidate(temp.Path, true);
        ReleaseSignature.Sign(temp.Path, privateKey, publicKey);
        var writes = 0;
        Command command = (_, args, _) =>
        {
            if (args[1] == "api" && args[^1].Contains("/git/ref/")) return new(0, $"{{\"object\":{{\"type\":\"tag\",\"sha\":\"{Obj}\"}}}}");
            if (args[1] == "api" && args[^1].Contains("/git/tags/")) return new(0, $"{{\"object\":{{\"type\":\"commit\",\"sha\":\"{Sha}\"}}}}");
            if (args[1] == "api") return new(0, $"[[{{\"tag_name\":\"{Tag}\",\"draft\":{draft.ToString().ToLowerInvariant()}}}]]");
            if (args[2] == "download")
            {
                Assert.That(args, Does.Contain("--repo"));
                Assert.That(args[Array.IndexOf(args, "--repo") + 1], Is.EqualTo(Repo));
                foreach (var file in Directory.GetFiles(temp.Path)) File.Copy(file, Path.Combine(args[^1], Path.GetFileName(file)));
                if (conflict) Write(args[^1], "unexpected", "conflict");
                return new(0, "");
            }
            writes++;
            return new(0, "");
        };
        Task Publish() => ReleaseTools.Publish(temp.Path, temp.Path, Repo, Tag, Sha, Obj, "true", command,
            _ => throw new AssertionException("No package read expected"), _ => throw new AssertionException("No package push expected"), publicKey);
        if (draft || conflict) await Assert.ThrowsAsync<InvalidOperationException>(async () => await Publish());
        else await Publish();
        Assert.That(writes, Is.Zero);
    }
}
