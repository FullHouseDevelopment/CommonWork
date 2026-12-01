using System.Text.Json.Nodes;
using FullHouse.Deployment;

namespace FullHouse.Deployment.Tests;

[TestFixture("FullHouse.Auth")]
[TestFixture("FullHouse.Billing")]
[Category("UnitTest")]
public sealed class ServiceProfileTests(string repo)
{
    private ServiceProfile Profile => ServiceProfile.Load(repo);

    [Test]
    public void ReviewedProfileRoundTrips()
    {
        Assert.That(ServiceProfile.Parse(repo, Profile.ToJson()).ToJson(), Is.EqualTo(Profile.ToJson()));
    }

    [TestCase("repository", "other")]
    [TestCase("role", "backup")]
    [TestCase("service", "../outside")]
    [TestCase("publicUrl", "http://example.invalid")]
    [TestCase("publicUrl", "https://user@example.invalid")]
    [TestCase("healthPath", "/../outside")]
    [TestCase("compose", "../../outside.yml")]
    [TestCase("imagePrefix", "unsafe:image")]
    [TestCase("network", "host/other")]
    [TestCase("portEnvironment", "PATH")]
    [TestCase("driver", "unknown")]
    [TestCase("startMode", "arbitrary")]
    public void InvalidProfileFieldsAreRejected(string field, string value)
    {
        var json = JsonNode.Parse(Profile.ToJson())!.AsObject();
        json[field] = value;
        Assert.That(() => ServiceProfile.Parse(repo, json.ToJsonString()), Throws.TypeOf<InvalidDataException>());
    }

    [Test]
    public void UnsafeArchivePathAndPortAreRejected()
    {
        var json = JsonNode.Parse(Profile.ToJson())!.AsObject();
        json["archivePaths"]!.AsArray().Add("../outside");
        Assert.That(() => ServiceProfile.Parse(repo, json.ToJsonString()), Throws.TypeOf<InvalidDataException>());
        json = JsonNode.Parse(Profile.ToJson())!.AsObject();
        json["hostPort"] = 22;
        Assert.That(() => ServiceProfile.Parse(repo, json.ToJsonString()), Throws.TypeOf<InvalidDataException>());
        Assert.That(Profile.AllowsArchivePath("deploy.override.yml", false), Is.False);
        Assert.That(Profile.AllowsArchivePath(".env", false), Is.False);
    }

    [Test]
    public void StatusHealthRequiresSelectedReleaseWhenRequested()
    {
        var profile = Profile;
        if (profile.HealthKind == "oidc")
        {
            Assert.DoesNotThrow(() => profile.ValidateHealth("{\"issuer\":\"https://auth.full-house.dev/realms/fullhouse\",\"jwks_uri\":\"https://auth.full-house.dev/certs\"}", "v1.2.3", new string('a', 40)));
            return;
        }
        var sha = new string('a', 40);
        var json = System.Text.Json.JsonSerializer.Serialize(new { status = "ok", tag = "v1.2.3", commit = sha });
        Assert.DoesNotThrow(() => profile.ValidateHealth(json, "v1.2.3", sha));
        Assert.That(() => profile.ValidateHealth(json, "v1.2.4", sha), Throws.TypeOf<InvalidDataException>());
        Assert.That(() => profile.ValidateHealth(json, "v1.2.3", new string('b', 40)), Throws.TypeOf<InvalidDataException>());
        Assert.That(() => profile.ValidateHealth("{\"status\":\"ok\"}", "v1.2.3", sha), Throws.TypeOf<InvalidDataException>());
    }

    [Test]
    public void RejectsWrongHealthIdentity()
    {
        var profile = Profile;
        var valid = profile.HealthKind == "oidc"
            ? "{\"issuer\":\"https://auth.full-house.dev/realms/fullhouse\",\"jwks_uri\":\"https://auth.full-house.dev/certs\"}"
            : "{\"status\":\"ok\"}";
        Assert.DoesNotThrow(() => profile.ValidateHealth(valid));
        Assert.That(() => profile.ValidateHealth("{\"issuer\":\"https://other.invalid\",\"jwks_uri\":\"https://other.invalid/certs\",\"status\":\"failed\"}"),
            Throws.TypeOf<InvalidDataException>());
    }
}
