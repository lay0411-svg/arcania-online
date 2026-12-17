namespace Server.Security;

/// <summary>Why a WebSocket handshake was refused by <see cref="WebSocketOriginPolicy"/>.</summary>
public enum OriginDecision {
    /// <summary>The handshake may proceed.</summary>
    Allowed = 0,

    /// <summary>The policy has an allowlist and the request's Origin is not on it.</summary>
    OriginNotAllowed = 1,
}

/// <summary>
/// Decides whether a browser page may open the game WebSocket, by comparing the handshake's <c>Origin</c> header with a
/// server-side allowlist.
/// </summary>
/// <remarks>
/// <para>
/// A WebSocket handshake is not covered by the same-origin policy: without this check any page the player visits can
/// open <c>ws://host/ws</c>. Authentication still requires a one-time ticket, so a hostile page cannot act as the player
/// unless it also holds a ticket; the Origin check closes the remaining gap (and any future cookie-based flow) by only
/// letting pages the operator lists connect.
/// </para>
/// <para>
/// <b>Requests without an <c>Origin</c> header are allowed.</b> Browsers always send it for WebSocket; non-browser
/// clients (the live tests, a desktop wrapper, a server-side bot) do not, and they cannot be impersonated by a web page.
/// </para>
/// <para>
/// With an empty allowlist the check is off — that is the development default, and <see cref="IsEnforced"/> lets the
/// startup log say so loudly. A deployment should list every client origin (for example
/// <c>https://lay0411-svg.github.io</c> for the published client and <c>http://127.0.0.1:8080</c> for a local dev server).
/// Comparison is scheme + host + port, case-insensitive, with a trailing slash ignored; <c>"*"</c> is not accepted as a
/// wildcard so an accidentally broad entry cannot silently disable the check.
/// </para>
/// </remarks>
public sealed class WebSocketOriginPolicy {
    private readonly HashSet<string> allowedOrigins;

    private WebSocketOriginPolicy(HashSet<string> allowedOrigins) {
        this.allowedOrigins = allowedOrigins;
    }

    /// <summary>A policy with no allowlist: every Origin (and no Origin) is accepted; the check is not enforced.</summary>
    public static WebSocketOriginPolicy Unrestricted { get; } = new(new HashSet<string>(StringComparer.Ordinal));

    /// <summary>True when an allowlist is configured and Origins are actually checked.</summary>
    public bool IsEnforced => allowedOrigins.Count > 0;

    /// <summary>Normalized allowed origins (scheme://host[:port]).</summary>
    public IReadOnlyCollection<string> AllowedOrigins => allowedOrigins;

    /// <summary>Builds a policy from configured origins; invalid entries are refused instead of ignored.</summary>
    /// <param name="origins">Entries such as <c>https://example.com</c> or <c>http://127.0.0.1:8080</c>.</param>
    /// <exception cref="FormatException">An entry is not an absolute http(s) origin with no path.</exception>
    public static WebSocketOriginPolicy Create(IEnumerable<string>? origins) {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in origins ?? Array.Empty<string>()) {
            if (string.IsNullOrWhiteSpace(entry)) {
                continue;
            }

            var normalized = Normalize(entry);
            if (normalized is null) {
                throw new FormatException($"WebSocket origin '{entry}' must look like https://host[:port] or http://host[:port] with no path.");
            }

            set.Add(normalized);
        }

        return set.Count == 0 ? Unrestricted : new WebSocketOriginPolicy(set);
    }

    /// <summary>Decides one handshake.</summary>
    /// <param name="originHeader">Raw <c>Origin</c> header value, or null/empty when the client sent none.</param>
    public OriginDecision Evaluate(string? originHeader) {
        if (!IsEnforced) {
            return OriginDecision.Allowed;
        }

        // No Origin header: not a browser page, so there is no page origin to check.
        if (string.IsNullOrWhiteSpace(originHeader)) {
            return OriginDecision.Allowed;
        }

        var normalized = Normalize(originHeader);
        return normalized is not null && allowedOrigins.Contains(normalized)
            ? OriginDecision.Allowed
            : OriginDecision.OriginNotAllowed;
    }

    /// <summary>Short operator-facing description used in the startup log and refusal messages.</summary>
    public string Describe() => IsEnforced
        ? $"origins allowed: {string.Join(", ", allowedOrigins.OrderBy(o => o, StringComparer.Ordinal))}"
        : "origin check disabled (auth.allowedOrigins is empty)";

    /// <summary>Normalizes an origin to <c>scheme://host[:port]</c>; null when it is not a usable origin.</summary>
    private static string? Normalize(string raw) {
        var text = raw.Trim().TrimEnd('/');
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri)) {
            return null;
        }

        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) {
            return null;
        }

        if (uri.AbsolutePath != "/" || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment)) {
            return null;
        }

        if (string.IsNullOrEmpty(uri.Host)) {
            return null;
        }

        var port = uri.IsDefaultPort ? string.Empty : $":{uri.Port}";
        return $"{uri.Scheme}://{uri.Host.ToLowerInvariant()}{port}";
    }
}
