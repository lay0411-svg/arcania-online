using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using Server.Security;

namespace Server;

/// <summary>Outcome of one authenticate attempt: the live (or reattached) session, or the reason the socket must be closed.</summary>
/// <param name="Succeeded">True when <paramref name="Session"/> holds an open connection slot for this attempt.</param>
/// <param name="Session">The session that now owns the new socket; null when the attempt failed.</param>
/// <param name="IsReconnect">True when the attempt reattached an existing session inside its reconnect grace window.</param>
/// <param name="ErrorMessage">Client-facing reason to send before closing; null on success.</param>
public readonly record struct SessionOpenResult(bool Succeeded, PlayerSession? Session, bool IsReconnect, string? ErrorMessage);

/// <summary>
/// Creates a new session or reattaches an existing one within the reconnect grace window.
/// Duplicate live connections and expired reconnect windows are rejected.
/// </summary>
/// <remarks>
/// Kept free of ASP.NET/WebSocket I/O (the socket is only stored, never read) so the session and reconnect rules can
/// be exercised directly by tests; <c>Server.cs</c> owns the socket lifetime around it.
/// </remarks>
public static class SessionAuthenticator {
    /// <summary>Attempts to open (or reattach) the session that owns <paramref name="webSocket"/>.</summary>
    /// <remarks>
    /// <paramref name="networkId"/> is canonicalized through <see cref="PlayerIdentity.TryNormalizeNetworkId"/> before it
    /// is used as a dictionary key, so spelling variants (case, surrounding whitespace) of one player share one session
    /// instead of creating a second live session for the same character.
    /// </remarks>
    public static SessionOpenResult TryOpenSession(
        string networkId,
        string characterName,
        string initialGameWorldId,
        WebSocket webSocket,
        bool isGm,
        ConcurrentDictionary<string, PlayerSession> sessionsByNetworkId,
        ConcurrentDictionary<Guid, PlayerSession> sessionsByServerId,
        DateTimeOffset nowUtc,
        IPAddress? remoteAddress = null,
        long accountId = 0,
        string? characterId = null) {
        ArgumentNullException.ThrowIfNull(webSocket);
        ArgumentNullException.ThrowIfNull(sessionsByNetworkId);
        ArgumentNullException.ThrowIfNull(sessionsByServerId);

        if (!PlayerIdentity.TryNormalizeNetworkId(networkId, out var canonicalNetworkId, out var networkIdError)) {
            return new SessionOpenResult(false, null, false, networkIdError);
        }

        if (!PlayerIdentity.TryNormalizeCharacterName(characterName, out var trimmedCharacterName, out var characterNameError)) {
            return new SessionOpenResult(false, null, false, characterNameError);
        }

        while (true) {
            if (sessionsByNetworkId.TryGetValue(canonicalNetworkId, out var existingSession)) {
                lock (existingSession.SyncRoot) {
                    if (existingSession.WebSocket is not null) {
                        return new SessionOpenResult(false, null, false, "This player is already connected.");
                    }
                    if (existingSession.CleanupStarted) {
                        return new SessionOpenResult(false, null, false, "Reconnect window has expired.");
                    }
                    if (!existingSession.DisconnectDeadlineUtc.HasValue) {
                        return new SessionOpenResult(false, null, false, "This player is already connected.");
                    }
                    if (existingSession.DisconnectDeadlineUtc.Value <= nowUtc) {
                        existingSession.CleanupStarted = true;
                        return new SessionOpenResult(false, null, false, "Reconnect window has expired.");
                    }

                    // A reattach continues the same character: the display name is what other players already saw in the
                    // world and in chat, so a different name here is either a bug or an impersonation attempt.
                    if (!PlayerIdentity.CharacterNamesEqual(existingSession.CharacterName, trimmedCharacterName)) {
                        Console.WriteLine(
                            $"[Server] Refused reconnect for session '{existingSession.NetworkId}': character name " +
                            $"'{trimmedCharacterName}' does not match the session's '{existingSession.CharacterName}'.");
                        return new SessionOpenResult(false, null, false, "Reconnect name does not match this character.");
                    }

                    // Grace-window takeover guard: only the address that authenticated this session may reattach it.
                    // A refused attempt leaves the session untouched, so the real client can still reconnect.
                    if (!ReconnectAddressPolicy.Matches(existingSession.RemoteAddress, remoteAddress)) {
                        Console.WriteLine(
                            $"[Server] Refused reconnect for session '{existingSession.NetworkId}': authenticated from " +
                            $"'{ReconnectAddressPolicy.Describe(existingSession.RemoteAddress)}', reattach attempted from " +
                            $"'{ReconnectAddressPolicy.Describe(remoteAddress)}'.");
                        return new SessionOpenResult(false, null, false, "Reconnect came from a different network address.");
                    }

                    // When the caller authenticated through a ticket, the account/character it proved must be the same
                    // ownership this session was opened with: another account cannot reattach a session even if it
                    // somehow names the same character key.
                    if (accountId > 0 && existingSession.AccountId != 0 && existingSession.AccountId != accountId) {
                        Console.WriteLine(
                            $"[Server] Refused reconnect for session '{existingSession.NetworkId}': account mismatch.");
                        return new SessionOpenResult(false, null, false, "Reconnect does not match this session.");
                    }

                    if (!string.IsNullOrEmpty(characterId) &&
                        existingSession.CharacterId.Length > 0 &&
                        !string.Equals(existingSession.CharacterId, characterId, StringComparison.Ordinal)) {
                        Console.WriteLine(
                            $"[Server] Refused reconnect for session '{existingSession.NetworkId}': character mismatch.");
                        return new SessionOpenResult(false, null, false, "Reconnect does not match this session.");
                    }

                    existingSession.WebSocket = webSocket;
                    existingSession.DisconnectDeadlineUtc = null;
                    existingSession.CleanupStarted = false;
                    existingSession.CharacterName = trimmedCharacterName;
                    existingSession.IsGm = isGm;
                    existingSession.RemoteAddress = remoteAddress;
                    if (accountId > 0) {
                        existingSession.AccountId = accountId;
                    }

                    if (!string.IsNullOrEmpty(characterId)) {
                        existingSession.CharacterId = characterId;
                    }

                    LogGmStatus(existingSession, isGm, isReconnect: true);
                    return new SessionOpenResult(true, existingSession, true, null);
                }
            }

            if (IsCharacterNameInUse(trimmedCharacterName, canonicalNetworkId, sessionsByNetworkId)) {
                return new SessionOpenResult(false, null, false, "That character name is already in use.");
            }

            var newSession = new PlayerSession(canonicalNetworkId, Guid.NewGuid(), initialGameWorldId, webSocket, trimmedCharacterName) {
                IsGm = isGm,
                RemoteAddress = remoteAddress,
                AccountId = accountId,
                CharacterId = characterId ?? string.Empty,
            };
            if (!sessionsByNetworkId.TryAdd(canonicalNetworkId, newSession)) {
                continue;
            }
            if (!sessionsByServerId.TryAdd(newSession.SessionId, newSession)) {
                sessionsByNetworkId.TryRemove(networkId, out _);
                continue;
            }

            LogGmStatus(newSession, isGm, isReconnect: false);
            return new SessionOpenResult(true, newSession, false, null);
        }
    }

    /// <summary>
    /// True when another session that is still live or still inside its reconnect grace already uses
    /// <paramref name="characterName"/>. Sessions already marked for cleanup no longer reserve their name, so a player
    /// who comes back after the grace window is not blocked by their own stale entry.
    /// </summary>
    /// <remarks>
    /// Public so <c>Server.cs</c> can re-check after it replaces a client-supplied name with the name stored with the
    /// character: the first check runs before that replacement, so a stored name could otherwise enter twice.
    /// </remarks>
    public static bool IsCharacterNameInUse(
        string characterName,
        string exceptNetworkId,
        ConcurrentDictionary<string, PlayerSession> sessionsByNetworkId) {
        var canonicalNetworkId = PlayerIdentity.NormalizeNetworkId(exceptNetworkId);
        foreach (var (otherNetworkId, otherSession) in sessionsByNetworkId) {
            if (string.Equals(otherNetworkId, canonicalNetworkId, StringComparison.OrdinalIgnoreCase)) {
                continue;
            }

            string otherName;
            bool otherStillReserves;
            lock (otherSession.SyncRoot) {
                otherName = otherSession.CharacterName;
                otherStillReserves = !otherSession.CleanupStarted;
            }

            if (otherStillReserves && PlayerIdentity.CharacterNamesEqual(otherName, characterName)) {
                return true;
            }
        }

        return false;
    }

    /// <summary>Logs the admin flag resolved for a session so operators can see who holds GM authority.</summary>
    private static void LogGmStatus(PlayerSession session, bool isGm, bool isReconnect) {
        if (isGm) {
            Console.WriteLine(
                $"[Server] Session '{session.NetworkId}' authenticated as GM (reconnect: {isReconnect}).");
        }
    }
}
