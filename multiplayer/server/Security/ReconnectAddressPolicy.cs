using System.Net;
using System.Net.Sockets;

namespace Server.Security;

/// <summary>
/// Reconnect-takeover defence for the reconnect grace window.
/// </summary>
/// <remarks>
/// The bundled handshake trusts a client-supplied network id, so anyone who learns (or guesses) another player's id
/// could previously reattach that player's still-in-grace session and take over their character for the remaining
/// window. The protocol has no token to prove the reattaching socket is the same client, and it cannot be changed here
/// without breaking existing clients, so this is a temporary, best-effort check: a reconnect is only accepted from the
/// same network address the session authenticated from.
/// <para>
/// <b>Known limits.</b> Players behind one NAT (a household, a café, a mobile carrier CGNAT) share an address, so a
/// client on the same address can still take over. IPv6 addresses rotate their interface identifier, so the check
/// compares the routed /64 prefix rather than the full address; a client that moves network or changes prefix must wait
/// out the grace window (at most a few seconds) and log in fresh. The real fix is the Phase 1 account/token handshake,
/// which should replace this policy rather than be layered on top of it.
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
