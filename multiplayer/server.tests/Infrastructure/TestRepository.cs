using System.Text.Json;

namespace Server.Tests.Infrastructure;

/// <summary>
/// Locates the repository checkout the tests run against. The server reads <c>Config/*.json</c> and
/// <c>Config/maps/*.amd</c> relative to its working directory; tests must not depend on that, so every path here is
/// derived from the compiled test assembly location by walking up to the folder that owns
/// <c>multiplayer/server/Config/Settings.json</c>.
/// </summary>
internal static class TestRepository {
    private static readonly Lazy<string> root = new(FindRoot);

    /// <summary>Absolute path of the repository root (the folder containing <c>multiplayer/</c>).</summary>
    public static string Root => root.Value;

    /// <summary>Absolute path of <c>multiplayer/server/Config</c>.</summary>
    public static string ServerConfigDirectory => Path.Combine(Root, "multiplayer", "server", "Config");

    /// <summary>Absolute path of <c>multiplayer/server/Config/maps</c>.</summary>
    public static string MapsDirectory => Path.Combine(ServerConfigDirectory, "maps");

    /// <summary>Case-insensitive deserializer options, matching <see cref="Server.Config"/>.</summary>
    public static JsonSerializerOptions JsonOptions { get; } = new() { PropertyNameCaseInsensitive = true };

    /// <summary>Deserializes a JSON file that lives under <c>multiplayer/server/Config</c>.</summary>
    public static T LoadConfig<T>(string fileName) where T : class {
        var path = Path.Combine(ServerConfigDirectory, fileName);
        var json = File.ReadAllText(path);
        return JsonSerializer.Deserialize<T>(json, JsonOptions)
            ?? throw new InvalidOperationException($"Failed to deserialize '{path}' as {typeof(T).Name}.");
    }

    private static string FindRoot() {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null) {
            if (File.Exists(Path.Combine(directory.FullName, "multiplayer", "server", "Config", "Settings.json"))) {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new InvalidOperationException(
            $"Could not locate the repository root (multiplayer/server/Config/Settings.json) above '{AppContext.BaseDirectory}'.");
    }
}
