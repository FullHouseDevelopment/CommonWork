using FullHouse.Deployment;

try
{
    switch (args)
    {
        case ["bundle", var assets, var bundleRepo, var bundleTag]:
            DeploymentTools.WriteBundle(Console.OpenStandardOutput(), assets, bundleRepo, bundleTag);
            break;
        case ["verify-bundle", var repo, var bundle, var destination, var tag, var sha, var tagObject, var publicKey]:
            DeploymentTools.VerifyBundle(bundle, destination, repo, tag, sha, tagObject, publicKey);
            break;
        case ["profile", var profileRepo]:
            Console.WriteLine(ServiceProfile.Load(profileRepo).ToJson());
            break;
        case ["compose", var composeRepo, var candidate, var runtimeEnv, var composeTag]:
            ComposePolicy.Validate(ServiceProfile.Load(composeRepo), Console.In.ReadToEnd(), candidate, runtimeEnv, composeTag,
                Environment.GetEnvironmentVariable);
            break;
        case ["health", var selectedHealthRepo, var selectedTag, var selectedSha]:
            ServiceProfile.Load(selectedHealthRepo).ValidateHealth(Console.In.ReadToEnd(), selectedTag, selectedSha);
            break;
        case ["health", var healthRepo]:
            ServiceProfile.Load(healthRepo).ValidateHealth(Console.In.ReadToEnd());
            break;
        case ["database-connection", var service, var path]:
            // Consumed only by the trusted receiver via command substitution.
            foreach (var line in DeploymentTools.DatabaseConnection(service, path)) Console.WriteLine(line);
            break;
        default:
            throw new InvalidDataException("Invalid deployment helper arguments");
    }
    return 0;
}
catch (Exception)
{
    Console.Error.WriteLine("Deployment helper rejected the input.");
    return 1;
}
