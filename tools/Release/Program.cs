using FullHouse.Release;

static string Env(string name) => Environment.GetEnvironmentVariable(name) ?? throw new InvalidOperationException($"Missing {name}");
try
{
    var root = Path.GetFullPath(Environment.GetEnvironmentVariable("FULLHOUSE_RELEASE_ROOT") ?? Environment.GetEnvironmentVariable("GITHUB_WORKSPACE") ?? Directory.GetCurrentDirectory());
    switch (args)
    {
        case ["resolve", var tag]:
        {
            var identity = ReleaseTools.Resolve(root, tag, ReleaseTools.Execute);
            File.AppendAllText(Env("GITHUB_OUTPUT"), $"sha={identity.Sha}\nversion={identity.Version}\ntag_object={identity.TagObject}\n");
            break;
        }
        case ["pack", var output, var version, var sha]:
        {
            ReleaseTools.Pack(root, Path.GetFullPath(output, root), version, sha, ReleaseTools.Execute);
            break;
        }
        case ["verify", var directory, var tag, var sha, var obj, var mode]:
        {
            ReleaseTools.Verify(Path.GetFullPath(directory, root), Env("GH_REPO"), tag, sha, obj, mode);
            break;
        }
        case ["verify-signed", var signedDirectory, var signedTag, var signedSha, var signedObject, var signedMode, var publicKey]:
            ReleaseTools.Verify(Path.GetFullPath(signedDirectory, root), Env("GH_REPO"), signedTag, signedSha, signedObject, signedMode, publicKey);
            break;
        case ["sign", var signDirectory, var signTag, var signSha, var signObject, var signMode, var privateKey, var exportedKey]:
            var candidate = Path.GetFullPath(signDirectory, root);
            ReleaseTools.Verify(candidate, Env("GH_REPO"), signTag, signSha, signObject, signMode);
            FullHouse.Deployment.ReleaseSignature.Sign(candidate, privateKey, exportedKey);
            break;
        case ["publish", var directory, var tag, var sha, var obj, var mode, var publicationKey]:
        {
            var actor = Env("GITHUB_ACTOR");
            var token = Env("GH_TOKEN");
            using (var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(60) })
                await ReleaseTools.Publish(root, Path.GetFullPath(directory, root), Env("GH_REPO"), tag, sha, obj, mode, ReleaseTools.Execute,
                    path => ReleaseTools.ReadRemotePackage(path, http, actor, token),
                    path => ReleaseTools.PushPackage(root, path, actor, token, ReleaseTools.Execute), publicationKey);
            break;
        }
        default:
            throw new InvalidOperationException("Expected resolve, pack, verify, verify-signed, sign or publish and their arguments");
    }
    return 0;
}
catch (Exception exception)
{
    // Never dump arbitrary HTTP/process output, URLs, or credential-bearing errors.
    Console.Error.WriteLine(exception is InvalidOperationException ? exception.Message : $"Release operation failed: {exception.GetType().Name}");
    return 1;
}
