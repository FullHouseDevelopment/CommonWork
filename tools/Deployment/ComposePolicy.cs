using System.Text.Json;

namespace FullHouse.Deployment;

// Defense in depth for an approved publisher; not a sandbox for untrusted YAML.
public static class ComposePolicy
{
    private static void Require(bool valid)
    {
        if (!valid) throw new InvalidDataException("Resolved Compose configuration violates deployment policy");
    }
    private static void Only(JsonElement element, params string[] keys) =>
        Require(element.ValueKind == JsonValueKind.Object &&
            element.EnumerateObject().All(p => keys.Contains(p.Name, StringComparer.Ordinal)) &&
            element.EnumerateObject().Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() == element.EnumerateObject().Count());
    private static bool Is(JsonElement element, string key, string value) =>
        element.TryGetProperty(key, out var property) && property.ValueKind == JsonValueKind.String && property.GetString() == value;
    private static bool NullOrAbsent(JsonElement element, string key) =>
        !element.TryGetProperty(key, out var value) || value.ValueKind == JsonValueKind.Null;
    private static bool EmptyObjectOrAbsent(JsonElement element, string key) =>
        !element.TryGetProperty(key, out var value) || value.ValueKind == JsonValueKind.Object && !value.EnumerateObject().Any();
    private static bool IsTrue(JsonElement element, string key) =>
        element.TryGetProperty(key, out var property) && property.ValueKind == JsonValueKind.True;
    private static bool IsNumber(JsonElement element, string key, int expected) =>
        element.TryGetProperty(key, out var property) &&
        (property.ValueKind == JsonValueKind.Number && property.TryGetInt32(out var actual) && actual == expected ||
         property.ValueKind == JsonValueKind.String && property.GetString() == expected.ToString(System.Globalization.CultureInfo.InvariantCulture));
    private static bool ExactStrings(JsonElement element, string key, params string[] expected) =>
        element.TryGetProperty(key, out var array) && array.ValueKind == JsonValueKind.Array &&
        array.EnumerateArray().All(x => x.ValueKind == JsonValueKind.String) &&
        array.EnumerateArray().Select(x => x.GetString()).SequenceEqual(expected);

    public static void Validate(ServiceProfile profile, string json, string candidate, string runtimeEnv, string tag,
        Func<string, string?> readEnvironment)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        Only(root, "name", "services", "networks");
        Require(Is(root, "name", profile.Project));
        var services = root.GetProperty("services");
        Only(services, profile.Role);
        var service = services.GetProperty(profile.Role);
        Only(service, "image", "pull_policy", "command", "restart", "environment", "ports", "networks",
            "healthcheck", "volumes", "env_file", "read_only", "tmpfs", "security_opt", "cap_drop", "entrypoint");
        Require(NullOrAbsent(service, "entrypoint"));
        Require(Is(service, "image", profile.ImagePrefix + ":" + tag) && Is(service, "pull_policy", "never"));
        var ports = service.GetProperty("ports");
        Require(ports.ValueKind == JsonValueKind.Array && ports.GetArrayLength() == 1);
        var port = ports[0];
        Only(port, "target", "published", "host_ip", "protocol", "mode");
        Require(IsNumber(port, "target", 8080) && IsNumber(port, "published", profile.HostPort) &&
            Is(port, "host_ip", "127.0.0.1") && Is(port, "protocol", "tcp") &&
            (!port.TryGetProperty("mode", out _) || Is(port, "mode", "ingress")));
        var serviceNetworks = service.GetProperty("networks");
        Only(serviceNetworks, profile.NetworkKey);
        var attachment = serviceNetworks.GetProperty(profile.NetworkKey);
        Require(attachment.ValueKind == JsonValueKind.Null ||
            attachment.ValueKind == JsonValueKind.Object && !attachment.EnumerateObject().Any());
        var networks = root.GetProperty("networks");
        Only(networks, profile.NetworkKey);
        var network = networks.GetProperty(profile.NetworkKey);
        Only(network, "name", "external", "ipam");
        Require(Is(network, "name", profile.Network) && IsTrue(network, "external") && EmptyObjectOrAbsent(network, "ipam"));
        var environment = service.GetProperty("environment");
        Require(environment.ValueKind == JsonValueKind.Object);
        void RequireRuntime(string name)
        {
            var value = readEnvironment(name);
            Require(!string.IsNullOrEmpty(value) && Is(environment, name, value));
        }

        if (profile.StartMode == "keycloak")
        {
            RequireRuntime("KC_DB_URL");
            RequireRuntime("KC_DB_USERNAME");
            RequireRuntime("KC_DB_PASSWORD");
            Require(Is(environment, "KC_DB", "postgres") && Is(environment, "KC_HOSTNAME", profile.PublicUrl));
            Require(ExactStrings(service, "command", "start", "--import-realm"));
            Require(!service.TryGetProperty("env_file", out _));
            var mounts = service.GetProperty("volumes");
            Require(mounts.ValueKind == JsonValueKind.Array && mounts.GetArrayLength() == 1);
            var mount = mounts[0];
            Only(mount, "type", "source", "target", "read_only", "bind");
            var realm = Path.GetFullPath(Path.Combine(candidate, "keycloak", "fullhouse-realm.json"));
            Require(Is(mount, "type", "bind") && Is(mount, "source", realm) &&
                Is(mount, "target", "/opt/keycloak/data/import/fullhouse-realm.json") && IsTrue(mount, "read_only") &&
                File.Exists(realm) && !File.GetAttributes(realm).HasFlag(FileAttributes.ReparsePoint));
            if (mount.TryGetProperty("bind", out var bind))
            {
                Only(bind, "create_host_path", "propagation");
                Require(!bind.TryGetProperty("propagation", out _) || Is(bind, "propagation", "rprivate"));
            }
        }
        else
        {
            RequireRuntime(profile.ConnectionEnvironment!);
            Require(Is(environment, profile.IssuerEnvironment!, profile.Issuer!) &&
                Is(environment, "ASPNETCORE_URLS", "http://+:8080"));
            // All mounts remain forbidden except the operator-provisioned Billing
            // Publisher credential at one fixed source and one read-only target.
            if (environment.TryGetProperty("GOOGLE_APPLICATION_CREDENTIALS", out _))
            {
                Require(profile.Repository == "FullHouse.Billing" &&
                    Is(environment, "GOOGLE_APPLICATION_CREDENTIALS", "/run/secrets/google-play.json"));
                var mounts = service.GetProperty("volumes");
                Require(mounts.ValueKind == JsonValueKind.Array && mounts.GetArrayLength() == 1);
                var mount = mounts[0];
                Only(mount, "type", "source", "target", "read_only", "bind");
                var credential = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(runtimeEnv))!, "play-service-account.json");
                Require(Is(mount, "type", "bind") && Is(mount, "source", credential) &&
                    Is(mount, "target", "/run/secrets/google-play.json") && IsTrue(mount, "read_only") &&
                    File.Exists(credential) && !File.GetAttributes(credential).HasFlag(FileAttributes.ReparsePoint));
                var bind = mount.GetProperty("bind");
                Only(bind, "create_host_path", "propagation");
                // Compose 2.40.3 omits false from its normalized JSON ("bind": {}).
                // The receiver emits explicit create_host_path: false in long syntax;
                // an explicit true, null, or non-boolean still fails closed.
                Require((!bind.TryGetProperty("create_host_path", out var createHostPath) ||
                    createHostPath.ValueKind == JsonValueKind.False) &&
                    (!bind.TryGetProperty("propagation", out _) || Is(bind, "propagation", "rprivate")));
            }
            else Require(!service.TryGetProperty("volumes", out _));
            Require(NullOrAbsent(service, "command") &&
                IsTrue(service, "read_only") && ExactStrings(service, "tmpfs", "/tmp") &&
                ExactStrings(service, "security_opt", "no-new-privileges:true") && ExactStrings(service, "cap_drop", "ALL"));
            if (service.TryGetProperty("env_file", out var files))
            {
                Require(files.ValueKind == JsonValueKind.Array && files.GetArrayLength() == 1);
                var file = files[0];
                Only(file, "path", "required");
                Require(Is(file, "path", Path.GetFullPath(runtimeEnv)) && IsTrue(file, "required"));
            }
        }
    }
}
