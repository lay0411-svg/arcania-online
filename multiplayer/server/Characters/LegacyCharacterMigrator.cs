using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Server.Persistence;
using Server.Security;

namespace Server.Characters;

/// <summary>What one migration run did, for the startup log and for tests.</summary>
/// <param name="CharactersDirectory">Directory that was scanned.</param>
/// <param name="BackupDirectory">Timestamped backup taken before any write, or <see langword="null"/> when nothing needed migrating.</param>
/// <param name="ScannedFiles">Number of <c>*.json</c> files found.</param>
/// <param name="Migrated">Characters newly registered as unclaimed.</param>
/// <param name="AlreadyRegistered">Files whose character was already in the store (skipped, untouched).</param>
/// <param name="Skipped">Files that could not be registered (unreadable, not a character state, unusable file name).</param>
/// <param name="Warnings">One line per skipped file, safe to log.</param>
public sealed record LegacyMigrationReport(
    string CharactersDirectory,
    string? BackupDirectory,
    int ScannedFiles,
    int Migrated,
    int AlreadyRegistered,
    int Skipped,
    IReadOnlyList<string> Warnings) {
    /// <summary>True when this run wrote at least one character.</summary>
    public bool MigratedAnything => Migrated > 0;
}

/// <summary>What a restore from a backup did.</summary>
/// <param name="BackupDirectory">Backup that was read.</param>
/// <param name="CharactersDirectory">Directory the files were copied back into.</param>
/// <param name="Restored">Files copied back and verified by hash.</param>
/// <param name="Failed">Files that could not be restored.</param>
/// <param name="Warnings">One line per failure.</param>
public sealed record LegacyRestoreReport(
    string BackupDirectory,
    string CharactersDirectory,
    int Restored,
    int Failed,
    IReadOnlyList<string> Warnings);

/// <summary>
/// Brings pre-account character save files (<c>Chars.dev/{networkId}.json</c>) into the character store without deciding
/// who owned them.
/// </summary>
/// <remarks>
/// <para>
/// <b>The legacy files stay where they are but are no longer authoritative.</b> Since Phase 1-3 the running server reads
/// and writes characters only in the SQLite store; the JSON files are kept untouched (and backed up first) for recovery
/// and comparison by <see cref="CharacterStoreAudit"/>. What this migrator adds is a row per file in the character table,
/// marked unclaimed (<c>account_id</c> NULL), so ownership can be attached deliberately later. It never guesses an owner:
/// an old file whose name happens to look like an account name proves nothing.
/// </para>
/// <para>
/// <b>Nothing is written before the backup is verified.</b> The whole directory is copied to
/// <c>{directory}.backup.{yyyyMMddTHHmmssZ}</c> and every file is compared by SHA-256; if any copy differs, the backup is
/// removed and the run stops without touching the database.
/// </para>
/// <para>
/// <b>Running it again is safe.</b> A file is identified by its canonical name (<c>legacy_network_id</c>, unique in the
/// store), and an already-registered file is skipped — its row is not rewritten, so a character saved since the last run
/// is never rolled back to an older snapshot. When every file is already registered, no backup is taken either, so a
/// server restart does not litter the directory with backup folders.
/// </para>
/// </remarks>
public sealed class LegacyCharacterMigrator {
    private readonly ICharacterRepository characters;
    private readonly TimeProvider clock;
    private readonly Action<string> log;

    /// <summary>Creates a migrator over <paramref name="characters"/>.</summary>
    /// <param name="characters">Store the characters are registered in.</param>
    /// <param name="clock">Clock for the back-up timestamp and row timestamps.</param>
    /// <param name="log">Receives one line per skipped file and per completed run; defaults to doing nothing.</param>
    public LegacyCharacterMigrator(ICharacterRepository characters, TimeProvider? clock = null, Action<string>? log = null) {
        this.characters = characters ?? throw new ArgumentNullException(nameof(characters));
        this.clock = clock ?? TimeProvider.System;
        this.log = log ?? (_ => { });
    }

    /// <summary>
    /// Registers every character save file in <paramref name="charactersDirectory"/> that is not registered yet.
    /// </summary>
    /// <param name="charactersDirectory">Directory holding <c>{networkId}.json</c> saves.</param>
    /// <param name="cancellationToken">Cancels between files; a cancelled run leaves the files untouched.</param>
    public async Task<LegacyMigrationReport> MigrateAsync(string charactersDirectory, CancellationToken cancellationToken = default) {
        ArgumentException.ThrowIfNullOrWhiteSpace(charactersDirectory);

        var directory = Path.GetFullPath(charactersDirectory);
        var warnings = new List<string>();
        if (!Directory.Exists(directory)) {
            return new LegacyMigrationReport(directory, null, 0, 0, 0, 0, warnings);
        }

        var files = Directory.EnumerateFiles(directory, "*.json", SearchOption.TopDirectoryOnly)
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();

        var pending = new List<LegacyFile>();
        var alreadyRegistered = 0;
        var skipped = 0;

        foreach (var file in files) {
            cancellationToken.ThrowIfCancellationRequested();

            if (!TryReadLegacyFile(file, out var legacy, out var problem)) {
                skipped++;
                warnings.Add($"{Path.GetFileName(file)}: {problem}");
                continue;
            }

            if (await characters.FindByLegacyNetworkIdAsync(legacy.LegacyNetworkId, cancellationToken) is not null) {
                alreadyRegistered++;
                continue;
            }

            pending.Add(legacy);
        }

        if (pending.Count == 0) {
            var unchanged = new LegacyMigrationReport(directory, null, files.Length, 0, alreadyRegistered, skipped, warnings);
            log($"character store already holds every save in '{directory}' ({alreadyRegistered} registered, {skipped} skipped).");
            return unchanged;
        }

        var backupDirectory = CreateBackup(directory, clock.GetUtcNow());
        log($"backed up {files.Length} character file(s) to '{backupDirectory}' (verified by SHA-256).");

        var migrated = 0;
        foreach (var legacy in pending) {
            cancellationToken.ThrowIfCancellationRequested();

            try {
                await characters.RegisterLegacyAsync(
                    new NewLegacyCharacter(
                        legacy.LegacyNetworkId,
                        legacy.CharacterName,
                        PlayerIdentity.NormalizeCharacterNameKey(legacy.CharacterName),
                        legacy.StateJson,
                        clock.GetUtcNow()),
                    cancellationToken);
                migrated++;
            } catch (DuplicateLegacyCharacterException) {
                // Another run registered the same file between the check above and this insert.
                alreadyRegistered++;
            } catch (Exception ex) when (ex is IOException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException) {
                skipped++;
                warnings.Add($"{legacy.LegacyNetworkId}.json: {ex.Message}");
            }
        }

        var report = new LegacyMigrationReport(directory, backupDirectory, files.Length, migrated, alreadyRegistered, skipped, warnings);
        log($"migrated {migrated} character(s) from '{directory}' as unclaimed ({alreadyRegistered} already registered, {skipped} skipped).");
        foreach (var warning in warnings) {
            log($"skipped a legacy file — {warning}");
        }

        return report;
    }

    /// <summary>
    /// Copies every character save in <paramref name="charactersDirectory"/> into a new timestamped backup folder beside
    /// it and verifies the copies by SHA-256.
    /// </summary>
    /// <param name="charactersDirectory">Directory to back up.</param>
    /// <param name="nowUtc">Instant used in the folder name.</param>
    /// <returns>Absolute path of the verified backup folder.</returns>
    /// <exception cref="IOException">A copy is missing, truncated, or different; the partial backup is removed.</exception>
    public static string CreateBackup(string charactersDirectory, DateTimeOffset nowUtc) {
        ArgumentException.ThrowIfNullOrWhiteSpace(charactersDirectory);

        var source = Path.GetFullPath(charactersDirectory);
        var parent = Path.GetDirectoryName(source);
        if (string.IsNullOrEmpty(parent)) {
            throw new IOException($"'{source}' has no parent directory to put a backup beside.");
        }

        var stamp = nowUtc.UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        var backup = Path.Combine(parent, $"{Path.GetFileName(source)}.backup.{stamp}");
        var suffix = 1;
        while (Directory.Exists(backup)) {
            backup = Path.Combine(parent, $"{Path.GetFileName(source)}.backup.{stamp}-{suffix++}");
        }

        Directory.CreateDirectory(backup);
        try {
            foreach (var file in Directory.EnumerateFiles(source, "*.json", SearchOption.TopDirectoryOnly)) {
                File.Copy(file, Path.Combine(backup, Path.GetFileName(file)), overwrite: false);
            }

            if (!VerifyBackup(source, backup)) {
                throw new IOException($"Backup of '{source}' in '{backup}' does not match the source file by file.");
            }
        } catch {
            TryDeleteDirectory(backup);
            throw;
        }

        return backup;
    }

    /// <summary>True when every <c>*.json</c> file in <paramref name="sourceDirectory"/> exists in the backup with identical bytes.</summary>
    public static bool VerifyBackup(string sourceDirectory, string backupDirectory) {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(backupDirectory);

        if (!Directory.Exists(sourceDirectory) || !Directory.Exists(backupDirectory)) {
            return false;
        }

        var sourceFiles = Directory.EnumerateFiles(sourceDirectory, "*.json", SearchOption.TopDirectoryOnly)
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();
        var backupFiles = Directory.EnumerateFiles(backupDirectory, "*.json", SearchOption.TopDirectoryOnly)
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();

        if (sourceFiles.Length != backupFiles.Length) {
            return false;
        }

        for (var index = 0; index < sourceFiles.Length; index++) {
            if (!string.Equals(Path.GetFileName(sourceFiles[index]), Path.GetFileName(backupFiles[index]), StringComparison.Ordinal)) {
                return false;
            }

            if (!FileContentsEqual(sourceFiles[index], backupFiles[index])) {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Copies the character files of <paramref name="backupDirectory"/> back over <paramref name="charactersDirectory"/>,
    /// verifying each copy by SHA-256.
    /// </summary>
    /// <remarks>
    /// This is the recovery path for a migration gone wrong, or for a save accidentally edited by hand: the backup holds
    /// the files exactly as they were when the migrator first ran, and restoring them changes no database row (the
    /// unclaimed rows still point at the same file names).
    /// </remarks>
    public static LegacyRestoreReport RestoreBackup(string backupDirectory, string charactersDirectory) {
        ArgumentException.ThrowIfNullOrWhiteSpace(backupDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(charactersDirectory);

        var source = Path.GetFullPath(backupDirectory);
        var target = Path.GetFullPath(charactersDirectory);
        var warnings = new List<string>();
        if (!Directory.Exists(source)) {
            return new LegacyRestoreReport(source, target, 0, 0, new[] { $"Backup '{source}' does not exist." });
        }

        Directory.CreateDirectory(target);
        var restored = 0;
        var failed = 0;
        foreach (var file in Directory.EnumerateFiles(source, "*.json", SearchOption.TopDirectoryOnly).OrderBy(path => path, StringComparer.Ordinal)) {
            var destination = Path.Combine(target, Path.GetFileName(file));
            try {
                var temp = $"{destination}.{Guid.NewGuid():N}.restore";
                File.Copy(file, temp, overwrite: true);
                File.Move(temp, destination, overwrite: true);
                if (!FileContentsEqual(file, destination)) {
                    throw new IOException("restored file does not match the backup.");
                }

                restored++;
            } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
                failed++;
                warnings.Add($"{Path.GetFileName(file)}: {ex.Message}");
            }
        }

        return new LegacyRestoreReport(source, target, restored, failed, warnings);
    }

    /// <summary>Reads one save file into the pieces the store needs, or explains why it cannot be registered.</summary>
    /// <remarks>Shared with <see cref="CharacterStoreAudit"/> so the audit reads a file exactly as the migrator did.</remarks>
    internal static bool TryReadLegacyFile(string path, out LegacyFile legacy, out string? problem) {
        legacy = default!;
        problem = null;

        var fileName = Path.GetFileNameWithoutExtension(path);
        if (!PlayerIdentity.TryNormalizeNetworkId(fileName, out var legacyNetworkId, out var idError)) {
            problem = idError ?? "file name is not a usable network id.";
            return false;
        }

        string json;
        try {
            json = File.ReadAllText(path, Encoding.UTF8);
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            problem = ex.Message;
            return false;
        }

        if (!CharacterStateSerializer.TryDeserialize(json, out var state, out var parseError) || state is null) {
            problem = parseError ?? "not a character state.";
            return false;
        }

        // Deserialization alone is not proof: any JSON object satisfies a state whose properties are all optional and
        // silently becomes "no world, no name". A save the game wrote always names the world it was standing in, so a
        // file without one is not a character and must not be registered as one.
        if (string.IsNullOrWhiteSpace(state.GameWorldId)) {
            problem = "no game world in the file; not a character state.";
            return false;
        }

        // The stored name is the save's own name when it has one; an older file without a name keeps the file name it was
        // found under, which is what the JSON save path would have called that character.
        var characterName = PlayerIdentity.NormalizeCharacterName(state.CharacterName);
        if (characterName.Length == 0) {
            characterName = PlayerIdentity.NormalizeCharacterName(fileName);
        }

        if (characterName.Length == 0) {
            problem = "no usable character name in the file or its name.";
            return false;
        }

        legacy = new LegacyFile(legacyNetworkId, characterName, json);
        return true;
    }

    private static bool FileContentsEqual(string left, string right) {
        var leftInfo = new FileInfo(left);
        var rightInfo = new FileInfo(right);
        if (!leftInfo.Exists || !rightInfo.Exists || leftInfo.Length != rightInfo.Length) {
            return false;
        }

        return string.Equals(Sha256(left), Sha256(right), StringComparison.Ordinal);
    }

    private static string Sha256(string path) {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static void TryDeleteDirectory(string path) {
        try {
            if (Directory.Exists(path)) {
                Directory.Delete(path, recursive: true);
            }
        } catch (IOException) {
            // A backup folder that cannot be removed is still not a verified backup; the caller is told the run failed.
        }
    }

    /// <summary>One candidate save file, already read and validated.</summary>
    internal sealed record LegacyFile(string LegacyNetworkId, string CharacterName, string StateJson);
}
