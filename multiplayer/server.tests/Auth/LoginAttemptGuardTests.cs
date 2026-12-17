using System.Net;
using Server.Auth;
using Server.Characters;
using Server.Tests.Infrastructure;
using Xunit;

namespace Server.Tests.Auth;

/// <summary>
/// Phase 1-4 login protection: per-address request budgets, per-account failure lockout with automatic release, reset on
/// success, independence between accounts/addresses, concurrency, and the enumeration-free generic answer.
/// </summary>
public sealed class LoginAttemptGuardTests {
    private const string Password = AuthTestDefaults.Password;

    private static LoginRateLimitPolicy Policy(int ipMax = 5, int windowSeconds = 60, int maxFailures = 3, int lockSeconds = 300) =>
        new(ipMax, TimeSpan.FromSeconds(windowSeconds), maxFailures, TimeSpan.FromSeconds(lockSeconds));

    [Fact]
    public void IpBudget_AllowsConfiguredRequestsThenRejects_AndRecoversAfterWindow() {
        var clock = new ManualTimeProvider(AuthTestDefaults.StartUtc);
        var guard = new LoginAttemptGuard(clock, Policy(ipMax: 3, windowSeconds: 10));

        Assert.True(guard.BeginAttempt("203.0.113.10", "hero").Allowed);
        Assert.True(guard.BeginAttempt("203.0.113.10", "hero").Allowed);
        Assert.True(guard.BeginAttempt("203.0.113.10", "hero").Allowed);

        var rejected = guard.BeginAttempt("203.0.113.10", "hero");
        Assert.False(rejected.Allowed);
        Assert.Equal(LoginGateFailure.IpRateLimited, rejected.Failure);
        Assert.Equal(TimeSpan.FromSeconds(10), rejected.RetryAfter);

        clock.Advance(TimeSpan.FromSeconds(9));
        Assert.False(guard.BeginAttempt("203.0.113.10", "hero").Allowed);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(guard.BeginAttempt("203.0.113.10", "hero").Allowed);
    }

    [Fact]
    public void IpBudget_IsPerAddress_OneAddressRunningOutDoesNotAffectAnother() {
        var clock = new ManualTimeProvider(AuthTestDefaults.StartUtc);
        var guard = new LoginAttemptGuard(clock, Policy(ipMax: 2));

        Assert.True(guard.BeginAttempt("198.51.100.1", "a").Allowed);
        Assert.True(guard.BeginAttempt("198.51.100.1", "b").Allowed);
        Assert.False(guard.BeginAttempt("198.51.100.1", "c").Allowed);
        Assert.True(guard.BeginAttempt("198.51.100.2", "c").Allowed);
    }

    [Fact]
    public void AccountFailures_LockTheName_AndUnlockAutomaticallyWhenTheLockoutElapses() {
        var clock = new ManualTimeProvider(AuthTestDefaults.StartUtc);
        var guard = new LoginAttemptGuard(clock, Policy(ipMax: 100, maxFailures: 3, lockSeconds: 60));

        for (var i = 0; i < 3; i++) {
            Assert.True(guard.BeginAttempt($"203.0.113.{i + 1}", "Hero").Allowed);
            guard.RecordFailure("Hero");
        }

        Assert.True(guard.IsAccountLocked("HERO ")); // same canonical bucket regardless of casing/whitespace
        var locked = guard.BeginAttempt("203.0.113.99", "hero");
        Assert.False(locked.Allowed);
        Assert.Equal(LoginGateFailure.AccountLocked, locked.Failure);
        Assert.Equal(TimeSpan.FromSeconds(60), locked.RetryAfter);

        clock.Advance(TimeSpan.FromSeconds(59));
        Assert.False(guard.BeginAttempt("203.0.113.99", "hero").Allowed);

        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.False(guard.IsAccountLocked("hero"));
        Assert.True(guard.BeginAttempt("203.0.113.99", "hero").Allowed);
    }

    [Fact]
    public void Success_ResetsTheAccountsFailureRecord() {
        var clock = new ManualTimeProvider(AuthTestDefaults.StartUtc);
        var guard = new LoginAttemptGuard(clock, Policy(ipMax: 100, maxFailures: 3, lockSeconds: 60));

        guard.BeginAttempt("203.0.113.1", "hero");
        guard.RecordFailure("hero");
        guard.BeginAttempt("203.0.113.1", "hero");
        guard.RecordFailure("hero");
        guard.RecordSuccess("hero");

        // The two failures before the success no longer count, so two more do not reach the threshold of three.
        guard.BeginAttempt("203.0.113.1", "hero");
        guard.RecordFailure("hero");
        guard.BeginAttempt("203.0.113.1", "hero");
        guard.RecordFailure("hero");
        Assert.False(guard.IsAccountLocked("hero"));
        Assert.True(guard.BeginAttempt("203.0.113.1", "hero").Allowed);
    }

    [Fact]
    public void ManyAddressesAttackingOneAccount_StillLockThatAccount_MultiIpAttack() {
        var clock = new ManualTimeProvider(AuthTestDefaults.StartUtc);
        var guard = new LoginAttemptGuard(clock, Policy(ipMax: 100, maxFailures: 3, lockSeconds: 120));

        for (var i = 0; i < 3; i++) {
            // Every failure comes from a fresh address so no address budget is touched.
            Assert.True(guard.BeginAttempt($"198.51.100.{i + 1}", "victim").Allowed);
            guard.RecordFailure("victim");
        }

        var blocked = guard.BeginAttempt("198.51.100.250", "victim");
        Assert.False(blocked.Allowed);
        Assert.Equal(LoginGateFailure.AccountLocked, blocked.Failure);
    }

    [Fact]
    public void DifferentAccounts_AreIndependent_OneLockedTheOtherStillAllowed() {
        var clock = new ManualTimeProvider(AuthTestDefaults.StartUtc);
        var guard = new LoginAttemptGuard(clock, Policy(ipMax: 100, maxFailures: 2, lockSeconds: 60));

        guard.BeginAttempt("203.0.113.1", "locked");
        guard.RecordFailure("locked");
        guard.BeginAttempt("203.0.113.1", "locked");
        guard.RecordFailure("locked");

        Assert.True(guard.IsAccountLocked("locked"));
        Assert.False(guard.IsAccountLocked("other"));
        Assert.True(guard.BeginAttempt("203.0.113.1", "other").Allowed);
    }

    [Fact]
    public async Task ConcurrentRequests_CannotOverspendTheAddressBudget() {
        var clock = new ManualTimeProvider(AuthTestDefaults.StartUtc);
        var guard = new LoginAttemptGuard(clock, Policy(ipMax: 5, windowSeconds: 60));

        var results = await Task.WhenAll(
            Enumerable.Range(0, 40).Select(_ => Task.Run(() => guard.BeginAttempt("203.0.113.50", $"user{_ % 7}"))));

        Assert.Equal(5, results.Count(r => r.Allowed));
        Assert.Equal(35, results.Count(r => !r.Allowed && r.Failure == LoginGateFailure.IpRateLimited));
    }

    [Fact]
    public async Task ConcurrentFailures_OnOneAccount_EndLockedAndNeverUnlockBySuccess() {
        var clock = new ManualTimeProvider(AuthTestDefaults.StartUtc);
        var guard = new LoginAttemptGuard(clock, Policy(ipMax: 1000, maxFailures: 5, lockSeconds: 30));

        await Task.WhenAll(Enumerable.Range(0, 30).Select(i => Task.Run(() => {
            guard.BeginAttempt($"203.0.113.{i % 250 + 1}", "hero");
            guard.RecordFailure("hero");
        })));

        Assert.True(guard.IsAccountLocked("hero"));
        Assert.False(guard.BeginAttempt("203.0.113.200", "hero").Allowed);
    }

    [Fact]
    public async Task LoginService_WrongPasswordOnUnknownAndRegisteredNames_LockTheSameWay_NoEnumeration() {
        using var store = await new TempCharacterStore().InitializeAsync();
        var clock = new ManualTimeProvider(AuthTestDefaults.StartUtc);
        var auth = new AuthService(store.Accounts, AuthTestDefaults.Hasher, clock);
        var tickets = new AuthTicketStore(clock, TimeSpan.FromSeconds(60));
        var characters = new CharacterService(store.Characters, clock);
        var guard = new LoginAttemptGuard(clock, Policy(ipMax: 100, maxFailures: 3, lockSeconds: 60));
        var service = new LoginTicketService(auth, tickets, characters, guard);
        Assert.True((await service.RegisterAsync("Hero", Password)).Succeeded);

        for (var i = 0; i < 3; i++) {
            var real = await service.LoginAsync("hero", "wrong password", $"203.0.113.{i + 1}");
            var ghost = await service.LoginAsync("ghost", "wrong password", $"198.51.100.{i + 1}");
            Assert.False(real.Succeeded);
            Assert.False(ghost.Succeeded);
            Assert.False(real.RateLimited || ghost.RateLimited);
            Assert.Equal(AuthMessages.InvalidCredentials, real.Message);
            Assert.Equal(real.Message, ghost.Message);
        }

        // Both names are now locked and answer identically, even when the real one is given its correct password.
        var lockedReal = await service.LoginAsync("hero", Password, "192.0.2.1");
        var lockedGhost = await service.LoginAsync("ghost", Password, "192.0.2.2");
        Assert.True(lockedReal.RateLimited && lockedGhost.RateLimited);
        Assert.Equal(lockedReal.Message, lockedGhost.Message);
        Assert.Equal(lockedReal.RetryAfter, lockedGhost.RetryAfter);
        Assert.Null(lockedReal.Ticket);
        Assert.Null(lockedGhost.Ticket);
        Assert.Equal(0, tickets.OutstandingCount);
    }

    [Fact]
    public async Task LoginService_AccountLocksAfterFailures_ThenWorksAfterTheLockoutExpires() {
        using var store = await new TempCharacterStore().InitializeAsync();
        var clock = new ManualTimeProvider(AuthTestDefaults.StartUtc);
        var auth = new AuthService(store.Accounts, AuthTestDefaults.Hasher, clock);
        var tickets = new AuthTicketStore(clock, TimeSpan.FromSeconds(60));
        var characters = new CharacterService(store.Characters, clock);
        var guard = new LoginAttemptGuard(clock, Policy(ipMax: 100, maxFailures: 3, lockSeconds: 30));
        var service = new LoginTicketService(auth, tickets, characters, guard);
        Assert.True((await service.RegisterAsync("Hero", Password)).Succeeded);

        for (var i = 0; i < 3; i++) {
            Assert.False((await service.LoginAsync("hero", "wrong", "203.0.113.7")).Succeeded);
        }

        var locked = await service.LoginAsync("hero", Password, "203.0.113.7");
        Assert.False(locked.Succeeded);
        Assert.True(locked.RateLimited);

        clock.Advance(TimeSpan.FromSeconds(30));
        var unlocked = await service.LoginAsync("hero", Password, "203.0.113.7");
        Assert.True(unlocked.Succeeded, unlocked.Message);
        Assert.NotNull(unlocked.Ticket);
    }

    [Fact]
    public async Task LoginService_SuccessfulLogin_ClearsEarlierFailures() {
        using var store = await new TempCharacterStore().InitializeAsync();
        var clock = new ManualTimeProvider(AuthTestDefaults.StartUtc);
        var auth = new AuthService(store.Accounts, AuthTestDefaults.Hasher, clock);
        var tickets = new AuthTicketStore(clock, TimeSpan.FromSeconds(60));
        var characters = new CharacterService(store.Characters, clock);
        var guard = new LoginAttemptGuard(clock, Policy(ipMax: 100, maxFailures: 3, lockSeconds: 60));
        var service = new LoginTicketService(auth, tickets, characters, guard);
        Assert.True((await service.RegisterAsync("Hero", Password)).Succeeded);

        Assert.False((await service.LoginAsync("hero", "wrong", "203.0.113.7")).Succeeded);
        Assert.False((await service.LoginAsync("hero", "wrong", "203.0.113.7")).Succeeded);
        Assert.True((await service.LoginAsync("hero", Password, "203.0.113.7")).Succeeded);
        Assert.False((await service.LoginAsync("hero", "wrong", "203.0.113.7")).Succeeded);
        Assert.False((await service.LoginAsync("hero", "wrong", "203.0.113.7")).Succeeded);

        // Without the reset the next attempt would already be locked; with it, the account is still usable.
        var next = await service.LoginAsync("hero", Password, "203.0.113.7");
        Assert.True(next.Succeeded, next.Message);
    }

    [Fact]
    public async Task LoginService_AddressBudget_StopsCredentialAttemptsAcrossDifferentAccounts() {
        using var store = await new TempCharacterStore().InitializeAsync();
        var clock = new ManualTimeProvider(AuthTestDefaults.StartUtc);
        var auth = new AuthService(store.Accounts, AuthTestDefaults.Hasher, clock);
        var tickets = new AuthTicketStore(clock, TimeSpan.FromSeconds(60));
        var characters = new CharacterService(store.Characters, clock);
        var guard = new LoginAttemptGuard(clock, Policy(ipMax: 3, windowSeconds: 60, maxFailures: 100));
        var service = new LoginTicketService(auth, tickets, characters, guard);
        Assert.True((await service.RegisterAsync("Hero", Password)).Succeeded);
        Assert.True((await service.RegisterAsync("Other", Password)).Succeeded);

        Assert.True((await service.LoginAsync("hero", Password, "203.0.113.8")).Succeeded);
        Assert.True((await service.LoginAsync("other", Password, "203.0.113.8")).Succeeded);
        Assert.True((await service.LoginAsync("hero", Password, "203.0.113.8")).Succeeded);

        var throttled = await service.LoginAsync("hero", Password, "203.0.113.8");
        Assert.False(throttled.Succeeded);
        Assert.True(throttled.RateLimited);
        Assert.Equal(AuthMessages.TooManyAttempts, throttled.Message);

        // Another address is unaffected.
        Assert.True((await service.LoginAsync("hero", Password, "203.0.113.9")).Succeeded);
    }

    [Fact]
    public async Task CreateCharacter_UsesTheSameGuard_SoWrongCredentialsCannotBypassTheLockout() {
        using var store = await new TempCharacterStore().InitializeAsync();
        var clock = new ManualTimeProvider(AuthTestDefaults.StartUtc);
        var auth = new AuthService(store.Accounts, AuthTestDefaults.Hasher, clock);
        var tickets = new AuthTicketStore(clock, TimeSpan.FromSeconds(60));
        var characters = new CharacterService(store.Characters, clock);
        var guard = new LoginAttemptGuard(clock, Policy(ipMax: 100, maxFailures: 2, lockSeconds: 60));
        var service = new LoginTicketService(auth, tickets, characters, guard);
        Assert.True((await service.RegisterAsync("Hero", Password)).Succeeded);

        Assert.True((await service.CreateCharacterAsync("hero", "wrong", "Aragorn", "203.0.113.1")).Unauthorized);
        Assert.True((await service.CreateCharacterAsync("hero", "wrong", "Aragorn", "203.0.113.1")).Unauthorized);

        var locked = await service.CreateCharacterAsync("hero", Password, "Aragorn", "203.0.113.1");
        Assert.False(locked.Succeeded);
        Assert.True(locked.RateLimited);

        clock.Advance(TimeSpan.FromSeconds(60));
        var created = await service.CreateCharacterAsync("hero", Password, "Aragorn", "203.0.113.1");
        Assert.True(created.Succeeded, created.Message);
    }

    [Fact]
    public void TrustedProxyResolver_DefaultsToPeerAndOnlyHonoursHeadersFromTrustedProxies() {
        var defaultResolver = new ClientIpResolver(null);
        Assert.False(defaultResolver.HasTrustedProxies);
        Assert.Equal(IPAddress.Parse("203.0.113.5"), defaultResolver.Resolve(IPAddress.Parse("203.0.113.5"), "6.6.6.6, 203.0.113.9"));

        var behindLocalProxy = new ClientIpResolver(new[] { "127.0.0.1" });
        Assert.True(behindLocalProxy.HasTrustedProxies);
        // Peer is not the proxy: forwarded header is ignored.
        Assert.Equal(IPAddress.Parse("203.0.113.5"), behindLocalProxy.Resolve(IPAddress.Parse("203.0.113.5"), "1.1.1.1"));
        // Peer is the trusted proxy: the right-most untrusted hop is the client.
        Assert.Equal(IPAddress.Parse("203.0.113.9"), behindLocalProxy.Resolve(IPAddress.Loopback, "6.6.6.6, 203.0.113.9"));
    }

    [Fact]
    public void TrustedProxyResolver_SkipsTrustedHops_AndFallsBackOnMalformedInput() {
        var resolver = new ClientIpResolver(new[] { "127.0.0.1", "10.0.0.0/8" });

        // remote proxy -> internal proxy (10.1.2.3) -> client (198.51.100.7)
        Assert.Equal(
            IPAddress.Parse("198.51.100.7"),
            resolver.Resolve(IPAddress.Parse("10.1.2.3"), "198.51.100.7, 10.4.5.6"));

        // Malformed hop: walk stops at the last parsed hop rather than trusting something further left.
        Assert.Equal(
            IPAddress.Parse("10.9.9.9"),
            resolver.Resolve(IPAddress.Parse("10.0.0.1"), "not-an-ip, 10.9.9.9"));

        // Empty header falls back to the peer.
        Assert.Equal(IPAddress.Parse("10.0.0.1"), resolver.Resolve(IPAddress.Parse("10.0.0.1"), ""));

        // IPv4-mapped peer normalises to IPv4 before checking the trusted ranges.
        Assert.Equal(
            IPAddress.Parse("198.51.100.7"),
            resolver.Resolve(IPAddress.Loopback.MapToIPv6(), "198.51.100.7"));
    }

    [Fact]
    public void TrustedProxyCidr_MatchesOnlyInsideTheRange_AndRejectsInvalidEntries() {
        Assert.True(TrustedProxyNetwork.TryParse("10.0.0.0/8", out var net, out _));
        Assert.True(net!.Contains(IPAddress.Parse("10.255.1.2")));
        Assert.False(net.Contains(IPAddress.Parse("11.0.0.1")));

        Assert.True(TrustedProxyNetwork.TryParse("::1", out var v6, out _));
        Assert.True(v6!.Contains(IPAddress.IPv6Loopback));
        Assert.False(v6.Contains(IPAddress.Loopback));

        Assert.False(TrustedProxyNetwork.TryParse("10.0.0.0/33", out _, out var error));
        Assert.NotNull(error);
        Assert.False(TrustedProxyNetwork.TryParse("proxy.local", out _, out _));
    }
}
