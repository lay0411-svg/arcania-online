namespace Server.Tests.Infrastructure;

/// <summary>A unique temp directory that deletes itself, used by tests that need a working directory on disk.</summary>
internal sealed class TempDirectory : IDisposable {
    public TempDirectory() {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "arcania-auth-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    /// <summary>Absolute path of the directory.</summary>
    public string Path { get; }

    public void Dispose() {
        try {
            if (Directory.Exists(Path)) {
                Directory.Delete(Path, recursive: true);
            }
        } catch (IOException) {
            // Best effort: a leftover temp directory must not fail a test run.
        }
    }
}
