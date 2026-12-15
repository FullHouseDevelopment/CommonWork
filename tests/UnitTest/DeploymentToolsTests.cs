using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FullHouse.Deployment;
using FullHouse.Release;

namespace FullHouse.Deployment.Tests;

[TestFixture("FullHouse.Auth", "keycloak"), TestFixture("FullHouse.Billing", "billing"), Category("UnitTest")]
public sealed class DeploymentBundleTests(string repo, string role)
{
    private string Repo => repo;
    private string Role => role;
    private const string Tag = "v1.2.3";
    private static readonly string Sha = new('a', 40);
    private static readonly string Obj = new('b', 40);
    private static readonly RSA SigningKey = RSA.Create(3072);

    private static byte[] Tar(IEnumerable<(string Name, byte[]? Data)> entries, bool gzip = false)
    {
        using var output = new MemoryStream();
        using (var compressed = gzip ? new GZipStream(output, CompressionMode.Compress, leaveOpen: true) : null)
        using (var writer = new TarWriter((Stream?)compressed ?? output, TarEntryFormat.Pax, leaveOpen: true))
        {
            foreach (var (name, bytes) in entries)
            {
                using var data = bytes is null ? null : new MemoryStream(bytes);
                var entry = new PaxTarEntry(bytes is null ? TarEntryType.SymbolicLink : TarEntryType.RegularFile, name);
                if (bytes is null) entry.LinkName = "../outside";
                else entry.DataStream = data;
                writer.WriteEntry(entry);
            }
        }
        return output.ToArray();
    }

    private Dictionary<string, byte[]> Assets(string? inner = null, string imageTag = Tag, bool package = false)
    {
        return new()
        {
            [$"{Repo}-{Tag}-deployment.tar.gz"] = Tar([(inner ?? $"{Repo}/README.md", Encoding.UTF8.GetBytes("fixture"))], true),
            [$"{Repo}-{Tag}-images.tar.gz"] = "image fixture"u8.ToArray(),
            ["images.json"] = JsonSerializer.SerializeToUtf8Bytes(new { tag = imageTag, platform = "linux/amd64", images = new Dictionary<string,string> { [Role] = "sha256:" + new string('c',64), ["backup"] = "sha256:" + new string('d',64) } }),
            ["release-identity.txt"] = Encoding.UTF8.GetBytes($"tag={Tag}\ncommit={Sha}\ntag_object={Obj}\nservice_only={(package ? "false" : "true")}\n")
        };
    }

    private void Verify(Dictionary<string, byte[]> assets, string? failure = null, string? source = null, string? obj = null, bool package = false, IEnumerable<string>? sdkAssets = null)
    {
        using var temp = new TemporaryDirectory();
        var sums = string.Concat(assets.Select(pair => $"{Convert.ToHexStringLower(SHA256.HashData(pair.Value))}  {pair.Key}\n"));
        if (package) sums += new string('f',64) + "  Fixture.1.2.3.nupkg\n";
        foreach (var sdk in sdkAssets ?? []) sums += new string('e',64) + "  " + sdk + "\n";
        var entries = assets.Select(pair => (pair.Key, (byte[]?)pair.Value)).ToList();
        var manifest = Encoding.UTF8.GetBytes(sums);
        entries.Add(("SHA256SUMS", manifest));
        entries.Add(("SHA256SUMS.sig", SigningKey.SignData(manifest, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)));
        var publicKey = Path.Combine(temp.Path, "release.pub.pem");
        File.WriteAllText(publicKey, SigningKey.ExportSubjectPublicKeyInfoPem());
        switch (failure)
        {
            case "signature": entries[^1] = ("SHA256SUMS.sig", [0]); break;
            case "missing-signature": entries.RemoveAt(entries.Count - 1); break;
            case "checksum": entries[2] = ("images.json", [0]); break;
            case "missing": entries.RemoveAll(e => e.Item1 == "images.json"); break;
            case "duplicate": entries.Add(("images.json", [0])); break;
            case "symlink": entries.Add(("outside", null)); break;
        }
        var bundle = Path.Combine(temp.Path, "bundle.tar");
        File.WriteAllBytes(bundle, Tar(entries));
        var destination = Directory.CreateDirectory(Path.Combine(temp.Path, "verified")).FullName;
        try
        {
            DeploymentTools.VerifyBundle(bundle, destination, Repo, Tag, source ?? Sha, obj ?? Obj, publicKey);
        }
        finally
        {
            Assert.That(File.Exists(Path.Combine(temp.Path, "outside")), Is.False);
        }
        if (failure is null && source is null && obj is null)
            Assert.That(File.ReadAllText(Path.Combine(destination, Repo, "README.md")), Is.EqualTo("fixture"));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void ValidBundle(bool package) => Verify(Assets(package: package), package: package);

    [TestCase("python")]
    [TestCase("npm")]
    [TestCase("both")]
    public void UpgradedReceiverAcceptsSignedInventoryWithoutTransferringSdkAssets(string ecosystems)
    {
        var sdk = SdkArtifacts.For(Repo, Tag[1..]);
        var extra = new List<string>();
        if (ecosystems != "npm") extra.AddRange([sdk.Wheel, sdk.Source]);
        if (ecosystems != "python") extra.Add(sdk.Npm);
        Verify(Assets(package: true), package: true, sdkAssets: extra);
    }

    [Test]
    public void PublisherInventoryAndActualSenderAreCompatibleWithoutSdkTransfer()
    {
        if (!OperatingSystem.IsLinux()) Assert.Ignore("Portable release tools run on Linux");
        using var candidate = new TemporaryDirectory();
        using var keys = new TemporaryDirectory();
        using var destination = new TemporaryDirectory();
        foreach (var asset in Assets(package: true))
            File.WriteAllBytes(Path.Combine(candidate.Path, asset.Key), asset.Value);
        var name = Repo == "FullHouse.Auth" ? "auth" : "billing";
        using (var nuget = System.IO.Compression.ZipFile.Open(Path.Combine(candidate.Path, "Fixture.1.2.3.nupkg"), ZipArchiveMode.Create))
        using (var writer = new StreamWriter(nuget.CreateEntry("fixture.nuspec").Open()))
            writer.Write("<package><metadata><id>Fixture</id><version>1.2.3</version></metadata></package>");
        var metadata = Encoding.UTF8.GetBytes($"Name: fullhouse-{name}\nVersion: 1.2.3\n");
        using (var wheel = System.IO.Compression.ZipFile.Open(Path.Combine(candidate.Path, $"fullhouse_{name}-1.2.3-py3-none-any.whl"), ZipArchiveMode.Create))
        using (var stream = wheel.CreateEntry($"fullhouse_{name}-1.2.3.dist-info/METADATA").Open())
            stream.Write(metadata);
        File.WriteAllBytes(Path.Combine(candidate.Path, $"fullhouse_{name}-1.2.3.tar.gz"),
            Tar([($"fullhouse_{name}-1.2.3/PKG-INFO", metadata)], true));
        var npmMetadata = JsonSerializer.SerializeToUtf8Bytes(new {
            name = $"@fullhousedevelopment/{name}", version = "1.2.3",
            publishConfig = new { registry = "https://npm.pkg.github.com", access = "restricted" },
            repository = new { type = "git", url = $"git+https://github.com/FullHouseDevelopment/{Repo}.git", directory = "sdk/typescript" }
        });
        // Use the canonical ustar format accepted by npm; PAX is intentionally rejected.
        var npmPath = Path.Combine(candidate.Path, $"fullhousedevelopment-{name}-1.2.3.tgz");
        using (var file = File.Create(npmPath))
        using (var compressed = new GZipStream(file, CompressionMode.Compress))
        using (var writer = new TarWriter(compressed, TarEntryFormat.Ustar))
        using (var content = new MemoryStream(npmMetadata))
            writer.WriteEntry(new UstarTarEntry(TarEntryType.RegularFile, "package/package.json") { DataStream = content });
        File.WriteAllText(Path.Combine(candidate.Path, "SHA256SUMS"), ReleaseTools.Inventory(candidate.Path));
        var privateKey = Path.Combine(keys.Path, "private.pem");
        var publicKey = Path.Combine(keys.Path, "public.pem");
        File.WriteAllText(privateKey, SigningKey.ExportPkcs8PrivateKeyPem());
        ReleaseSignature.Sign(candidate.Path, privateKey, publicKey);
        Assert.That(ReleaseTools.Verify(candidate.Path, "FullHouseDevelopment/" + Repo, Tag, Sha, Obj, "false", publicKey), Has.Count.EqualTo(1));
        var bundle = Path.Combine(keys.Path, "bundle.tar");
        using (var output = File.Create(bundle))
            DeploymentTools.WriteBundle(output, candidate.Path, Repo, Tag);
        using (var input = File.OpenRead(bundle))
        using (var reader = new TarReader(input))
        {
            var actual = new List<string>();
            while (reader.GetNextEntry() is { } entry) actual.Add(entry.Name);
            Assert.That(actual, Is.EquivalentTo(new[] { "SHA256SUMS", "SHA256SUMS.sig", "release-identity.txt",
                "images.json", $"{Repo}-{Tag}-deployment.tar.gz", $"{Repo}-{Tag}-images.tar.gz" }));
        }
        DeploymentTools.VerifyBundle(bundle, destination.Path, Repo, Tag, Sha, Obj, publicKey);
        Assert.That(File.ReadAllText(Path.Combine(destination.Path, Repo, "README.md")), Is.EqualTo("fixture"));
    }

    [TestCase("wheel-only")]
    [TestCase("source-only")]
    [TestCase("foreign-service")]
    [TestCase("wrong-version")]
    [TestCase("wrong-nuget-version")]
    [TestCase("duplicate-nuget")]
    [TestCase("unknown")]
    public void ValidSignatureDoesNotAuthorizeUnexpectedSdkInventory(string scenario)
    {
        var sdk = SdkArtifacts.For(Repo, Tag[1..]);
        var other = SdkArtifacts.For(Repo == "FullHouse.Auth" ? "FullHouse.Billing" : "FullHouse.Auth", Tag[1..]);
        string[] extra = scenario switch
        {
            "wheel-only" => [sdk.Wheel],
            "source-only" => [sdk.Source],
            "foreign-service" => [other.Wheel, other.Source],
            "wrong-version" => [SdkArtifacts.For(Repo, "9.9.9").Npm],
            "wrong-nuget-version" => ["Fixture.9.9.9.nupkg"],
            "duplicate-nuget" => ["fixture.1.2.3.nupkg"],
            _ => ["unregistered.tar.gz"]
        };
        Assert.That(() => Verify(Assets(package: true), package: true, sdkAssets: extra), Throws.TypeOf<InvalidDataException>());
    }

    [Test]
    public void ServiceOnlyAndClientReleaseInventoriesCannotBeConfused()
    {
        var sdk = SdkArtifacts.For(Repo, Tag[1..]);
        Assert.That(() => Verify(Assets(), sdkAssets: [sdk.Npm]), Throws.TypeOf<InvalidDataException>());
        Assert.That(() => Verify(Assets(package: true), sdkAssets: [sdk.Npm]), Throws.TypeOf<InvalidDataException>());
    }

    [TestCase("signature")]
    [TestCase("missing-signature")]
    [TestCase("checksum")]
    [TestCase("missing")]
    [TestCase("duplicate")]
    [TestCase("symlink")]
    public void InvalidOuterBundle(string failure) => Assert.That(() => Verify(Assets(), failure), Throws.TypeOf<InvalidDataException>());

    [TestCase("other/README.md")]
    [TestCase("FullHouse.Auth/../../outside")]
    [TestCase("FullHouse.Billing/../../outside")]
    [TestCase("/outside")]
    [TestCase("FullHouse.Auth/deploy.override.yml")]
    [TestCase("FullHouse.Billing/.env")]
    public void InvalidInnerArchive(string name) => Assert.That(() => Verify(Assets(inner: name)), Throws.TypeOf<InvalidDataException>());

    [Test]
    public void WrongIdentityAndImageTagAreRejected()
    {
        Assert.That(() => Verify(Assets(), source: Obj), Throws.TypeOf<InvalidDataException>());
        Assert.That(() => Verify(Assets(), obj: Sha), Throws.TypeOf<InvalidDataException>());
        Assert.That(() => Verify(Assets(imageTag: "v9.9.9")), Throws.TypeOf<InvalidDataException>());
    }
}

[TestFixture("FullHouse.Auth", "fullhouse_auth", true), TestFixture("FullHouse.Billing", "fullhouse_billing", false), Category("UnitTest")]
public sealed class DatabaseConnectionTests(string repo, string database, bool jdbc)
{
    private string Repo => repo;
    private string Database => database;
    private string Values() => $"PGHOST=172.30.240.1\nPGPORT=5432\nPGDATABASE={Database}\nPGUSER={Database}\nPGPASSWORD={new string('a',64)}\nPGSSLMODE=require\n";
    private string[] Parse(string values)
    {
        using var temp = new TemporaryDirectory();
        var file = Path.Combine(temp.Path, "database.env");
        File.WriteAllText(file, values);
        return DeploymentTools.DatabaseConnection(Repo, file);
    }

    [Test]
    public void ValidConnection()
    {
        var password = new string('a',64);
        string[] expected = jdbc ? [$"jdbc:postgresql://172.30.240.1:5432/{Database}?sslmode=require", Database, password] : [$"Host=172.30.240.1;Port=5432;Database={Database};Username={Database};Password={password};SSL Mode=Require"];
        Assert.That(Parse(Values()), Is.EqualTo(expected));
    }

    [TestCase("PGHOST=172.30.240.1", "PGHOST=host?sslmode=disable")]
    [TestCase("PGPORT=5432", "PGPORT=65536")]
    [TestCase("PGDATABASE=", "PGDATABASE=wrong")]
    [TestCase("PGUSER=", "PGUSER=wrong")]
    [TestCase("PGSSLMODE=require", "PGSSLMODE=prefer")]
    [TestCase("PGSSLMODE=require\n", "")]
    public void InvalidConnectionValues(string oldValue, string newValue) =>
        Assert.That(() => Parse(Values().Replace(oldValue, newValue, StringComparison.Ordinal)), Throws.TypeOf<InvalidDataException>());

    [Test]
    public void RejectsDuplicateUnknownOrInjectedPassword()
    {
        foreach (var invalid in new[] { Values() + "PGHOST=other\n", Values() + "OTHER=value\n",
            Values().Replace(new string('a',64), "secret;other=value") })
            Assert.That(() => Parse(invalid), Throws.TypeOf<InvalidDataException>());
    }
}
