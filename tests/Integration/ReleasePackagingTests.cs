using FullHouse.Release;

namespace FullHouse.Release.Tests;

[TestFixture, Category("Integration")]
public sealed class ReleasePackagingTests
{
    [Test]
    public void TestedPackageCanBePackedAndConsumedFromLocalFeed()
    {
        using var temp = new TemporaryDirectory();
        var root = temp.Path;
        void Write(string path, string content)
        {
            var full = Path.Combine(root, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, content);
        }
        void Run(params string[] args) => ReleaseTools.Checked(ReleaseTools.Execute, root, args);
        Write("src/client/Client.csproj", """
            <Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework><PackageId>FullHouse.ReleaseFixture</PackageId></PropertyGroup></Project>
            """);
        Write("src/client/Client.cs", "namespace Fixture; public sealed class Client { public int Value => 42; }");
        Write("tests/unit/FixtureTests.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework><IsTestProject>true</IsTestProject><IsPackable>false</IsPackable></PropertyGroup>
              <ItemGroup>
                <PackageReference Include="Microsoft.NET.Test.Sdk" Version="18.12.0" />
                <PackageReference Include="NUnit" Version="5.0.0" />
                <PackageReference Include="NUnit3TestAdapter" Version="6.3.1" />
                <ProjectReference Include="../../src/client/Client.csproj" />
              </ItemGroup>
            </Project>
            """);
        Write("tests/unit/ClientTests.cs", "using NUnit.Framework; public sealed class ClientTests { [Test] public void Value() => Assert.That(new Fixture.Client().Value, Is.EqualTo(42)); }");
        Write(ReleaseTools.Manifest, "src/client/Client.csproj|tests/unit/FixtureTests.csproj|FullHouse.ReleaseFixture\n");
        var feed = Path.Combine(root, "feed");
        ReleaseTools.Pack(root, feed, "1.2.3", new string('0', 40), ReleaseTools.Execute);
        Assert.That(ReleaseTools.ReadPackage(Path.Combine(feed, "FullHouse.ReleaseFixture.1.2.3.nupkg")), Is.EqualTo(new PackageIdentity("FullHouse.ReleaseFixture", "1.2.3")));
        Write("consumer/Consumer.csproj", """
            <Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup><ItemGroup><PackageReference Include="FullHouse.ReleaseFixture" Version="1.2.3" /></ItemGroup></Project>
            """);
        Write("consumer/Consumer.cs", "public sealed class Consumer { public int Value => new Fixture.Client().Value; }");
        Run("dotnet", "restore", "consumer/Consumer.csproj", "--source", feed, "--packages", Path.Combine(root, "packages"));
        Run("dotnet", "build", "consumer/Consumer.csproj", "--configuration", "Release", "--no-restore");
        Assert.That(File.Exists(Path.Combine(root, "consumer/bin/Release/net10.0/Consumer.dll")), Is.True);
    }

    [Test]
    public void RealGitTagMustBeAnnotatedAndReachable()
    {
        using var temp = new TemporaryDirectory();
        void Git(params string[] args) => ReleaseTools.Checked(ReleaseTools.Execute, temp.Path, ["git", ..args]);
        Git("init", "-b", "main");
        Git("config", "user.name", "Fixture");
        Git("config", "user.email", "fixture@example.invalid");
        Git("commit", "--allow-empty", "-m", "main");
        Git("tag", "v1.0.0");
        Git("tag", "-a", "v1.0.1", "-m", "release");
        Git("checkout", "-b", "other");
        Git("commit", "--allow-empty", "-m", "other");
        Git("tag", "-a", "v1.0.2", "-m", "other");
        Git("checkout", "main");
        Assert.That(ReleaseTools.Resolve(temp.Path, "v1.0.1", ReleaseTools.Execute).Version, Is.EqualTo("1.0.1"));
        Assert.That(() => ReleaseTools.Resolve(temp.Path, "v1.0.0", ReleaseTools.Execute), Throws.InvalidOperationException);
        Assert.That(() => ReleaseTools.Resolve(temp.Path, "v1.0.2", ReleaseTools.Execute), Throws.InvalidOperationException);
    }
}
