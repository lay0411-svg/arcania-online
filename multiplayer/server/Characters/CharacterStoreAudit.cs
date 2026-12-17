using Server.Persistence;

namespace Server.Characters;

/// <summary>What the audit found for one JSON save file in <c>charsDirectory</c>.</summary>
/// <param name="FileName">File name inside the character directory.</param>
/// <param name="LegacyNetworkId">Canonical file name key the migrator registered the row under.</param>
/// <param name="Registered">True when a character row exists for this file.</param>
/// <param name="CharacterId">Row id when registered.</param>
/// <param name="AccountId">Owner when registered (null for an unclaimed legacy row).</param>
/// <param name="NameMatches">True when the row's display name equals the name read from the JSON file.</param>
/// <param name="StateMatches">True when the row's stored JSON text still equals the file byte for byte.</param>
public sealed record CharacterStoreAuditEntry(
    string FileName,
    string LegacyNetworkId,
    bool Registered,
    string? CharacterId,
    long? AccountId,
    bool NameMatches,
    bool StateMatches) {
    /// <summary>True when the row and the file still describe the same character state.</summary>
    public bool Identical => Registered && NameMatches && StateMatches;
}

/// <summary>Result of comparing the legacy JSON saves on disk with the SQLite character store.</summary>
/// <param name="CharactersDirectory">Directory that was compared.</param>
/// <param name="JsonFiles">Number of <c>*.json</c> files found.</param>
/// <param name="Registered">Files that have a character row.</param>
/// <param name="Identical">Files whose row still matches the file (name and state text).</param>
/// <param name="Differing">Files whose row exists but has a different name or state (for example after gameplay saves).</param>
/// <param name="NotRegistered">Files that have no character row (the store does not hold them yet).</param>
/// <param name="Skipped">Files that could not be read as a character state.</param>
/// <param name="OwnedRows">Character rows owned by an account (new characters and claimed ones).</param>
/// <param name="UnclaimedRows">Character rows that belong to nobody (legacy, unclaimed).</param>
/// <param name="LegacyRowsWithoutFile">Legacy rows whose original JSON file is no longer in the directory.</param>
/// <param name="Entries">One entry per readable file.</param>
/// <param name="Warnings">One line per unreadable file.</param>
public sealed record CharacterStoreAuditReport(
    string CharactersDirectory,
    int JsonFiles,
    int Registered,
    int Identical,
    int Differing,
    int NotRegistered,
    int Skipped,
    int OwnedRows,
    int UnclaimedRows,
    int LegacyRowsWithoutFile,
    IReadOnlyList<CharacterStoreAuditEntry> Entries,
    IReadOnlyList<string> Warnings) {
    /// <summary>True when the store and the JSON directory agree on every file and no legacy file is missing from the store.</summary>
    public bool Clean => Differing == 0 && NotRegistered == 0 && Skipped == 0 && LegacyRowsWithoutFile == 0;

    /// <summary>One-line, log-safe summary; never contains character state.</summary>
    public string ToLogLine() =>
        $"character store audit: {JsonFiles} JSON file(s) → {Registered} registered in SQLite " +
        $"({Identical} identical to the JSON snapshot, {Differing} differ because SQLite is authoritative), " +
        $"{NotRegistered} not registered, {Skipped} unreadable, {LegacyRowsWithoutFile} legacy row(s) without a file; " +
        $"rows: {OwnedRows} owned, {UnclaimedRows} unclaimed. JSON files are left untouched.";
}

/// <summary>
/// Read-only comparison procedure between the legacy JSON character directory and the SQLite character store.
/// </summary>
/// <remarks>
/// <para>
/// Phase 1-3 makes SQLite the single source of truth for reads and saves. The legacy JSON files stay on disk untouched
/// (and backed up by <see cref="LegacyCharacterMigrator"/>) as a recovery/reference copy, so the two can legitimately
/// drift once a character is played. This audit documents that drift instead of guessing which side is right: it never
/// writes a file or a row, never deletes anything, and never resolves a conflict by overwriting.
/// </para>
/// <para>
/// A file with <c>NotRegistered</c> (a save dropped into the directory after startup, or a failed migration) and a
/// legacy row without its file are both surfaced for an operator to inspect by hand.
/// </para>
/// </remarks>
public sealed class CharacterStoreAudit {
    private readonly ICharacterRepository characters;

    /// <summary>Creates the audit over <paramref name="characters"/>.</summary>
    public CharacterStoreAudit(ICharacterRepository characters) {
        this.characters = characters ?? throw new ArgumentNullException(nameof(characters));
    }

    /// <summary>Compares <paramref name="charactersDirectory"/> with the store without modifying either.</summary>
    /// <param name="charactersDirectory">Directory holding legacy <c>{networkId}.json</c> saves.</param>
    /// <param name="cancellationToken">Cancels between files.</param>
    public async Task<CharacterStoreAuditReport> RunAsync(string charactersDirectory, CancellationToken cancellationToken = default) {
        ArgumentException.ThrowIfNullOrWhiteSpace(charactersDirectory);
        var directory = Path.GetFullPath(charactersDirectory);
        var entries = new List<CharacterStoreAuditEntry>();
        var warnings = new List<string>();

        var files = Directory.Exists(directory)
            ? Directory.EnumerateFiles(directory, "*.json", SearchOption.TopDirectoryOnly).OrderBy(path => path, StringComparer.Ordinal).ToArray()
            : Array.Empty<string>();

        var registered = 0;
        var identical = 0;
        var differing = 0;
        var notRegistered = 0;
        var skipped = 0;
        var legacyIdsInFiles = new HashSet<string>(StringComparer.Ordinal);

        foreach (var file in files) {
            cancellationToken.ThrowIfCancellationRequested();
            if (!LegacyCharacterMigrator.TryReadLegacyFile(file, out var legacy, out var problem)) {
                skipped++;
                warnings.Add($"{Path.GetFileName(file)}: {problem}");
                continue;
            }

            legacyIdsInFiles.Add(legacy.LegacyNetworkId);
            var row = await characters.FindByLegacyNetworkIdAsync(legacy.LegacyNetworkId, cancellationToken);
            if (row is null) {
                notRegistered++;
                entries.Add(new CharacterStoreAuditEntry(
                    Path.GetFileName(file), legacy.LegacyNetworkId, Registered: false, CharacterId: null, AccountId: null, false, false));
                continue;
            }

            registered++;
            var nameMatches = string.Equals(row.Name, legacy.CharacterName, StringComparison.Ordinal);
            var stateMatches = string.Equals(row.StateJson, legacy.StateJson, StringComparison.Ordinal);
            if (nameMatches && stateMatches) {
                identical++;
            } else {
                differing++;
            }

            entries.Add(new CharacterStoreAuditEntry(
                Path.GetFileName(file), legacy.LegacyNetworkId, Registered: true, row.CharacterId, row.AccountId, nameMatches, stateMatches));
        }

        var allRows = await characters.ListAllAsync(cancellationToken);
        var ownedRows = 0;
        var unclaimedRows = 0;
        var legacyRowsWithoutFile = 0;
        foreach (var row in allRows) {
            if (row.AccountId is null) {
                unclaimedRows++;
            } else {
                ownedRows++;
            }

            if (row.LegacyNetworkId is not null && !legacyIdsInFiles.Contains(row.LegacyNetworkId)) {
                legacyRowsWithoutFile++;
            }
        }

        return new CharacterStoreAuditReport(
            directory,
            files.Length,
            registered,
            identical,
            differing,
            notRegistered,
            skipped,
            ownedRows,
            unclaimedRows,
            legacyRowsWithoutFile,
            entries,
            warnings);
    }
}
