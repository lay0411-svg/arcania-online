using Server.Security;
using Xunit;

namespace Server.Tests.Security;

/// <summary>
/// Phase 1-4 origin validation: the WebSocket only opens for pages the operator listed; a missing Origin (non-browser
/// client) is allowed; an empty allowlist disables the check but is reported as such; invalid entries are refused loudly
/// instead of being dropped silently.
/// </summary>
public sealed class WebSocketOriginPolicyTests {
    [Fact]
    public void ListedOrigin_IsAllowed_OthersAreRefused() {
        var policy = WebSocketOriginPolicy.Create(new[] { "https://lay0411-svg.github.io", "http://127.0.0.1:8080" });

        Assert.True(policy.IsEnforced);
        Assert.Equal(OriginDecision.Allowed, policy.Evaluate("https://lay0411-svg.github.io"));
        Assert.Equal(OriginDecision.Allowed, policy.Evaluate("http://127.0.0.1:8080"));
        Assert.Equal(OriginDecision.OriginNotAllowed, policy.Evaluate("https://evil.example"));
        Assert.Equal(OriginDecision.OriginNotAllowed, policy.Evaluate("http://127.0.0.1:8081"));
        Assert.Equal(OriginDecision.OriginNotAllowed, policy.Evaluate("https://lay0411-svg.github.io.evil.example"));
        Assert.Equal(OriginDecision.OriginNotAllowed, policy.Evaluate("http://lay0411-svg.github.io"));
    }

    [Fact]
    public void MissingOrigin_IsAllowed_BecauseOnlyBrowsersSendIt() {
        var policy = WebSocketOriginPolicy.Create(new[] { "https://example.com" });

        Assert.Equal(OriginDecision.Allowed, policy.Evaluate(null));
        Assert.Equal(OriginDecision.Allowed, policy.Evaluate(""));
        Assert.Equal(OriginDecision.Allowed, policy.Evaluate("   "));
    }

    [Fact]
    public void Comparison_IgnoresCaseTrailingSlashAndDefaultPort() {
        var policy = WebSocketOriginPolicy.Create(new[] { "HTTPS://Example.COM/", "http://localhost:8080/" });

        Assert.Equal(OriginDecision.Allowed, policy.Evaluate("https://example.com"));
        Assert.Equal(OriginDecision.Allowed, policy.Evaluate("https://EXAMPLE.com:443"));
        Assert.Equal(OriginDecision.Allowed, policy.Evaluate("http://localhost:8080"));
        Assert.Contains("https://example.com", policy.AllowedOrigins);
    }

    [Fact]
    public void EmptyAllowlist_DisablesTheCheck_AndSaysSo() {
        Assert.False(WebSocketOriginPolicy.Create(null).IsEnforced);
        Assert.False(WebSocketOriginPolicy.Create(Array.Empty<string>()).IsEnforced);
        Assert.False(WebSocketOriginPolicy.Create(new[] { "  " }).IsEnforced);
        Assert.Equal(OriginDecision.Allowed, WebSocketOriginPolicy.Create(null).Evaluate("https://anything.example"));
        Assert.Contains("disabled", WebSocketOriginPolicy.Create(null).Describe());
    }

    [Theory]
    [InlineData("example.com")]
    [InlineData("ftp://example.com")]
    [InlineData("https://example.com/path")]
    [InlineData("https://example.com/?q=1")]
    [InlineData("https://example.com/#frag")]
    [InlineData("*")]
    [InlineData("null")]
    public void InvalidEntries_AreRefused_NotDropped(string entry) {
        Assert.Throws<FormatException>(() => WebSocketOriginPolicy.Create(new[] { entry }));
    }

    [Fact]
    public void ShippedSettings_ListTheLocalDevClientAndThePublishedClient() {
        // The published client is served from GitHub Pages; a local dev server is on 8080.
        var settings = new Server.AuthConfig(AllowedOrigins: new[] {
            "http://127.0.0.1:8080",
            "http://localhost:8080",
            "https://lay0411-svg.github.io",
        });
        var policy = WebSocketOriginPolicy.Create(settings.ResolveAllowedOrigins());

        Assert.True(policy.IsEnforced);
        Assert.Equal(OriginDecision.Allowed, policy.Evaluate("https://lay0411-svg.github.io"));
        Assert.Equal(OriginDecision.OriginNotAllowed, policy.Evaluate("https://other.github.io"));
    }
}
