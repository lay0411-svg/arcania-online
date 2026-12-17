using Mmorpg.Network;
using Server.Auth;
using Server.Security;

namespace Server.Admin;

/// <summary>
/// Single place where server-side admin (GM) authority is decided: which client packets require it, and which
/// authenticated sessions hold it.
/// </summary>
/// <remarks>
/// The multiplayer client of this repository exposes developer dialogs that let a player rewrite their own
/// combat numbers, teleport anywhere, spawn items/monsters/NPCs, wipe every monster/NPC, occupy map cells, and
/// change the weather. Those payloads are debug/GM tooling, so the server must never act on them for a normal
/// player: a modified client can send any packet it likes. <see cref="RequiresAdmin"/> is therefore consulted at
/// the top of <see cref="Server.World.Game.GameWorld"/>'s client packet dispatch, before any handler runs.
/// </remarks>
public static class GmAccess {
    /// <summary>
    /// Client payloads that only an authenticated GM session may use. Every entry here is a server-authoritative
    /// write (stat tuning, teleport, item creation, summoning, mass removal, map occupancy, weather).
    /// </summary>
    /// <remarks>
    /// Deliberately absent: movement (<see cref="ClientMessage.PayloadOneofCase.RequestMovement"/>), run/walk and
    /// attack/idle state changes, attack type and dash-attack preferences, appearance, bag/equipment operations,
    /// pickups, drops, bow stance, spell casting, melee/ranged attacks, resurrection, death handling, chat,
    /// ping, logout, and portal world changes (<see cref="ClientMessage.PayloadOneofCase.WorldChangeRequest"/>).
    /// Those are normal gameplay and must keep working for players whose <c>IsGm</c> is <see langword="false"/>.
    /// </remarks>
    private static readonly HashSet<ClientMessage.PayloadOneofCase> adminPayloadCases = new() {
        // GM tuning sliders (PlayerDialog "sync with server").
        ClientMessage.PayloadOneofCase.ChangePlayerAttackDamageRequest,
        ClientMessage.PayloadOneofCase.ChangePlayerAttackRangeRequest,
        ClientMessage.PayloadOneofCase.ChangePlayerAttackSpeedRequest,
        ClientMessage.PayloadOneofCase.ChangePlayerAttackStunDurationRequest,
        ClientMessage.PayloadOneofCase.ChangePlayerCastSpeedRequest,
        ClientMessage.PayloadOneofCase.ChangePlayerMovementSpeedRequest,
        // Free teleport to any free cell (distinct from configured portal travel via WorldChangeRequest).
        ClientMessage.PayloadOneofCase.PlayerTeleportRequested,
        // Item creation.
        ClientMessage.PayloadOneofCase.CreateItemRequest,
        // Monster and NPC summon / mass removal.
        ClientMessage.PayloadOneofCase.SummonMonsterRequested,
        ClientMessage.PayloadOneofCase.KillAllMonstersRequested,
        ClientMessage.PayloadOneofCase.SummonNpcRequest,
        ClientMessage.PayloadOneofCase.KillAllNpcsRequest,
        // Map occupancy manipulation.
        ClientMessage.PayloadOneofCase.MakeServerCellOccupiedRequest,
        // World weather.
        ClientMessage.PayloadOneofCase.WeatherChangeRequest,
    };

    /// <summary>Payloads that require an authenticated GM session.</summary>
    public static IReadOnlyCollection<ClientMessage.PayloadOneofCase> AdminPayloadCases => adminPayloadCases;

    /// <summary>True when <paramref name="payloadCase"/> is admin-only and must be rejected for non-GM players.</summary>
    public static bool RequiresAdmin(ClientMessage.PayloadOneofCase payloadCase) {
        return adminPayloadCases.Contains(payloadCase);
    }

    /// <summary>
    /// True when the authenticated <paramref name="account"/> holds GM authority: its stored role is
    /// <see cref="AccountRole.Gm"/>, or the server-verified account username is listed in <c>Settings.json</c>
    /// <c>admin.gmNetworkIds</c>.
    /// </summary>
    /// <remarks>
    /// Phase 1-3 resolves this from the account row the ticket proved; nothing a client sends (a network id, a
    /// character id, a character name) can name an allowlist entry. The allowlist keeps its legacy setting name but is
    /// matched against the stored username, which is as server-held as the role column.
    /// </remarks>
    public static bool IsGm(AdminConfig? admin, Account account) {
        ArgumentNullException.ThrowIfNull(account);
        return account.IsGm || IsGm(admin, account.Username);
    }

    /// <summary>
    /// True when <paramref name="identifier"/> is listed in <c>Settings.json</c> <c>admin.gmNetworkIds</c>. Both sides
    /// go through <see cref="PlayerIdentity.NormalizeNetworkId"/> (trim + invariant lower-case), so case or whitespace
    /// variants of a listed id resolve to the same decision the session key uses; an empty or absent allowlist grants GM
    /// authority to nobody.
    /// </summary>
    /// <remarks>
    /// Phase 1-3 only calls this with a server-verified account username (through the <see cref="Account"/> overload);
    /// the original client-supplied network id is no longer trusted anywhere.
    /// </remarks>
    public static bool IsGm(AdminConfig? admin, string? identifier) {
        if (admin?.GmNetworkIds is not { Length: > 0 } gmNetworkIds || string.IsNullOrWhiteSpace(identifier)) {
            return false;
        }

        var candidate = PlayerIdentity.NormalizeNetworkId(identifier);
        // Usernames are already folded with Unicode KC by AccountRules; fold the allowlist entry the same way so a
        // full-width spelling cannot dodge or spoof the match.
        candidate = candidate.Normalize(System.Text.NormalizationForm.FormKC);
        if (candidate.Length == 0) {
            return false;
        }

        foreach (var gmNetworkId in gmNetworkIds) {
            if (string.IsNullOrWhiteSpace(gmNetworkId)) {
                continue;
            }

            var normalizedEntry = PlayerIdentity.NormalizeNetworkId(gmNetworkId).Normalize(System.Text.NormalizationForm.FormKC);
            if (string.Equals(normalizedEntry, candidate, StringComparison.Ordinal)) {
                return true;
            }
        }

        return false;
    }
}
