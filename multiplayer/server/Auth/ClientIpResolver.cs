using System.Net;
using System.Net.Sockets;

namespace Server.Auth;

/// <summary>
/// Decides which address a login attempt is attributed to: the socket's remote address by default, and a forwarded
/// address only when the socket came from a proxy the operator explicitly listed as trusted.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="System.Net.Http.Headers"/>' <c>X-Forwarded-For</c> is a client-appendable list, so trusting it from an
/// arbitrary peer would let anyone pick their own rate-limit bucket. The rule here is the usual one: when the peer is
/// not in <see cref="TrustedProxies"/>, headers are ignored entirely; when it is, the header is walked right to left,
/// skipping hops that are themselves trusted, and the first untrusted hop is the client. A malformed entry stops the
/// walk and the last trusted hop is used rather than anything further left (which the client controls).
/// </para>
/// <para>
/// Default configuration is an empty trusted-proxy list, so the socket address is always used until an operator names
/// their reverse proxy (loopback <c>127.0.0.1</c> for a proxy on the same host, or the proxy's private address).
/// </para>
/// </remarks>
public sealed class ClientIpResolver {
    /// <summary>Maximum accepted length of the <c>X-Forwarded-For</c> header, to bound parsing work.</summary>
    public const int MaxForwardedHeaderLength = 2048;

    private readonly TrustedProxySet trustedProxies;

    /// <summary>Creates a resolver over the configured trusted proxies (IP addresses or CIDR ranges).</summary>
    /// <param name="trustedProxies">Entries such as <c>127.0.0.1</c>, <c>::1</c>, or <c>10.0.0.0/8</c>; null or empty trusts none.</param>
    /// <exception cref="FormatException">An entry is not an IP address or CIDR range.</exception>
    public ClientIpResolver(IEnumerable<string>? trustedProxies) {
        trustedProxies = trustedProxies ?? Array.Empty<string>();
        if (!TrustedProxySet.TryParse(trustedProxies, out var parsed, out var error)) {
            throw new FormatException(error);
        }

        this.trustedProxies = parsed;
    }

    /// <summary>True when at least one proxy address is trusted (i.e. forwarded headers may be honoured).</summary>
    public bool HasTrustedProxies => trustedProxies.Count > 0;

    /// <summary>Trusted proxy networks this resolver recognises.</summary>
    public IReadOnlyList<TrustedProxyNetwork> TrustedProxies => trustedProxies.Networks;

    /// <summary>Number of trusted proxies configured (for tests/diagnostics).</summary>
    public int TrustedProxyCount => trustedProxies.Count;

    /// <summary>
    /// Resolves the client address from the socket peer and the raw <c>X-Forwarded-For</c> header value.
    /// </summary>
    /// <param name="remoteAddress">Address of the connected socket peer.</param>
    /// <param name="forwardedForHeader">Raw <c>X-Forwarded-For</c> header value, or null when absent.</param>
    /// <returns>The address to attribute the request to, or null when the peer address is unknown.</returns>
    public IPAddress? Resolve(IPAddress? remoteAddress, string? forwardedForHeader) {
        if (remoteAddress is null) {
            return null;
        }

        var peer = Normalize(remoteAddress);
        if (!trustedProxies.Contains(peer)) {
            return peer;
        }

        if (string.IsNullOrWhiteSpace(forwardedForHeader) || forwardedForHeader.Length > MaxForwardedHeaderLength) {
            return peer;
        }

        var hops = forwardedForHeader.Split(',');
        var candidate = peer;
        for (var index = hops.Length - 1; index >= 0; index--) {
            var hopText = hops[index].Trim();
            if (hopText.Length == 0) {
                return candidate;
            }

            // A hop may carry a port ("1.2.3.4:5678"); strip it for IPv4. IPv6 with brackets is not produced by proxies.
            if (!IPAddress.TryParse(hopText, out var hop)) {
                return candidate;
            }

            hop = Normalize(hop);
            candidate = hop;
            if (!trustedProxies.Contains(hop)) {
                return hop;
            }
        }

        // Every hop was a trusted proxy: the left-most entry is the closest thing to a client we have.
        return candidate;
    }

    /// <summary>Resolves without throwing: used by the HTTP routes where a malformed entry never justifies a 500.</summary>
    public IPAddress? ResolveOrNull(IPAddress? remoteAddress, string? forwardedForHeader) {
        try {
            return Resolve(remoteAddress, forwardedForHeader);
        } catch (FormatException) {
            return remoteAddress;
        }
    }

    private static IPAddress Normalize(IPAddress address) =>
        address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
}

/// <summary>One trusted proxy network: an address with a prefix length.</summary>
/// <param name="Network">Network address (IPv4 or IPv6).</param>
/// <param name="PrefixLength">Prefix bits (0..32 for IPv4, 0..128 for IPv6).</param>
public sealed record TrustedProxyNetwork(IPAddress Network, int PrefixLength) {
    /// <summary>True when <paramref name="address"/> falls inside this network.</summary>
    public bool Contains(IPAddress address) {
        var candidate = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        if (candidate.AddressFamily != Network.AddressFamily) {
            return false;
        }

        var bytes = candidate.GetAddressBytes();
        var networkBytes = Network.GetAddressBytes();
        var fullBytes = PrefixLength / 8;
        var remainingBits = PrefixLength % 8;
        for (var i = 0; i < fullBytes; i++) {
            if (bytes[i] != networkBytes[i]) {
                return false;
            }
        }

        if (remainingBits == 0) {
            return true;
        }

        var mask = (byte)(0xFF << (8 - remainingBits));
        return (bytes[fullBytes] & mask) == (networkBytes[fullBytes] & mask);
    }

    /// <summary>Parses <c>address</c> or <c>address/prefix</c>; returns false with a reason when invalid.</summary>
    public static bool TryParse(string? text, out TrustedProxyNetwork? network, out string? error) {
        network = null;
        if (string.IsNullOrWhiteSpace(text)) {
            error = "Trusted proxy entry is empty.";
            return false;
        }

        var trimmed = text.Trim();
        var slash = trimmed.IndexOf('/');
        var addressPart = slash >= 0 ? trimmed[..slash] : trimmed;
        if (!IPAddress.TryParse(addressPart, out var address)) {
            error = $"Trusted proxy '{trimmed}' is not an IP address or CIDR range.";
            return false;
        }

        address = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        var maxPrefix = address.AddressFamily == AddressFamily.InterNetwork ? 32 : 128;
        var prefix = maxPrefix;
        if (slash >= 0) {
            if (!int.TryParse(trimmed[(slash + 1)..], out prefix) || prefix < 0 || prefix > maxPrefix) {
                error = $"Trusted proxy '{trimmed}' has an invalid prefix length (0..{maxPrefix}).";
                return false;
            }
        }

        // Mask host bits so a range like 10.0.0.5/8 compares against the network address.
        var bytes = address.GetAddressBytes();
        for (var i = 0; i < bytes.Length * 8; i++) {
            if (i >= prefix) {
                bytes[i / 8] &= (byte)~(1 << (7 - (i % 8)));
            }
        }

        network = new TrustedProxyNetwork(new IPAddress(bytes), prefix);
        error = null;
        return true;
    }
}

/// <summary>An immutable set of trusted proxy networks.</summary>
public sealed class TrustedProxySet {
    private readonly TrustedProxyNetwork[] networks;

    private TrustedProxySet(TrustedProxyNetwork[] networks) {
        this.networks = networks;
    }

    /// <summary>An empty set: trusts no peer, so forwarded headers are never used.</summary>
    public static TrustedProxySet Empty { get; } = new(Array.Empty<TrustedProxyNetwork>());

    /// <summary>Number of configured networks.</summary>
    public int Count => networks.Length;

    /// <summary>Configured networks.</summary>
    public IReadOnlyList<TrustedProxyNetwork> Networks => networks;

    /// <summary>True when <paramref name="address"/> is inside any trusted proxy network.</summary>
    public bool Contains(IPAddress address) {
        var candidate = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        foreach (var network in networks) {
            if (network.Contains(candidate)) {
                return true;
            }
        }

        return false;
    }

    /// <summary>Parses a list of trusted proxy entries.</summary>
    public static bool TryParse(IEnumerable<string> entries, out TrustedProxySet set, out string? error) {
        var parsed = new List<TrustedProxyNetwork>();
        foreach (var entry in entries) {
            if (!TrustedProxyNetwork.TryParse(entry, out var network, out error)) {
                set = Empty;
                return false;
            }

            parsed.Add(network!);
        }

        set = parsed.Count == 0 ? Empty : new TrustedProxySet(parsed.ToArray());
        error = null;
        return true;
    }
}
