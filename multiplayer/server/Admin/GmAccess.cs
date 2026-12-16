using Mmorpg.Network;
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
    /// True when <paramref name="networkId"/> (the stable id sent in <c>AuthenticateRequest</c>) is listed in
    /// <c>Settings.json</c> <c>admin.gmNetworkIds</c>. Both sides go through <see cref="PlayerIdentity.NormalizeNetworkId"/>
    /// (trim + invariant lower-case), so case or whitespace variants of a listed id resolve to the same decision the
    /// session key uses; an empty or absent allowlist grants GM authority to nobody.
    /// </summary>
    public static bool IsGm(AdminConfig? admin, string? networkId) {
        if (admin?.GmNetworkIds is not { Length: > 0 } gmNetworkIds || string.IsNullOrWhiteSpace(networkId)) {
            return false;
        }

        var candidate = PlayerIdentity.NormalizeNetworkId(networkId);
        if (candidate.Length == 0) {
            return false;
        }

        foreach (var gmNetworkId in gmNetworkIds) {
            if (string.IsNullOrWhiteSpace(gmNetworkId)) {
                continue;
            }

            if (string.Equals(PlayerIdentity.NormalizeNetworkId(gmNetworkId), candidate, StringComparison.Ordinal)) {
                return true;
            }
        }

        return false;
    }
}
