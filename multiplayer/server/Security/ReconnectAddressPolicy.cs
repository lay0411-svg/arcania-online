using System.Net;
using System.Net.Sockets;

namespace Server.Security;

/// <summary>
/// Reconnect-takeover defence for the reconnect grace window.
/// </summary>
/// <remarks>
/// The pre-account handshake trusted a client-supplied network id, so anyone who learns (or guesses) another player's id
/// could previously reattach that player's still-in-grace session and take over their character. Phase 1-3 removed that
/// id entirely (the handshake requires a one-time login ticket, and the session key is the server-verified character id),
/// so a reattach already has to prove the same account with a fresh ticket. This address check is kept as defence in depth:
/// a reconnect is only accepted from the same network address the session authenticated from.
/// <para>
/// <b>Known limits.</b> Players behind one NAT (a household, a café, a mobile carrier CGNAT) share an address, so a
/// client on the same address can still take over. IPv6 addresses rotate their interface identifier, so the check
/// compares the routed /64 prefix rather than the full address; a client that moves network or changes prefix must wait
/// out the grace window (at most a few seconds) and log in fresh. The ticket handshake (Phase 1-3) is the primary
/// guard; this address check remains as an extra layer for reattaches.
/// </para>
/// </remarks>
public static class ReconnectAddressPolicy {
    /// <summary>
    /// Comparable key for an address: the IPv4 form for IPv4 and IPv4-mapped IPv6, and the /64 network prefix for IPv6.
    /// </summary>
    public static string? Describe(IPAddress? address) {
        if (address is null) {
            return null;
        }

        if (address.IsIPv4MappedToIPv6) {
            address = address.MapToIPv4();
        }

        if (address.AddressFamily == AddressFamily.InterNetwork) {
            return address.ToString();
        }

        var bytes = address.GetAddressBytes();
        if (bytes.Length != 16) {
            return address.ToString();
        }

        var prefix = new byte[16];
        Array.Copy(bytes, prefix, 8);
        return $"{new IPAddress(prefix)}/64";
    }

    /// <summary>
    /// True when a reattach may proceed. An address that was never recorded (test hosts, transports without a remote
    /// endpoint) cannot be compared and is allowed so a server misconfiguration does not lock every player out; the
    /// caller logs that case.
    /// </summary>
    public static bool Matches(IPAddress? recorded, IPAddress? candidate) {
        var recordedKey = Describe(recorded);
        var candidateKey = Describe(candidate);
        if (recordedKey is null || candidateKey is null) {
            return true;
        }

        return string.Equals(recordedKey, candidateKey, StringComparison.Ordinal);
    }
}
