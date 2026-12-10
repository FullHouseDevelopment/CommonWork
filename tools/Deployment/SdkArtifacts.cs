namespace FullHouse.Deployment;

public sealed record SdkArtifacts(string Wheel, string Source, string Npm)
{
    public static SdkArtifacts For(string repository, string version)
    {
        var service = repository switch
        {
            "FullHouse.Auth" => "auth",
            "FullHouse.Billing" => "billing",
            _ => throw new InvalidOperationException("Unknown service package profile")
        };
        return new($"fullhouse_{service}-{version}-py3-none-any.whl",
            $"fullhouse_{service}-{version}.tar.gz", $"fullhousedevelopment-{service}-{version}.tgz");
    }

    public bool Contains(string name) => name == Wheel || name == Source || name == Npm;
}
