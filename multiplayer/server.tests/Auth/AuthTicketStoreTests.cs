using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Reflection;
using Server.Auth;
using Server.Tests.Infrastructure;
using Xunit;

namespace Server.Tests.Auth;

/// <summary>
/// One-time WebSocket login tickets: 256-bit random values bound to an account, accepted once, rejected after their
/// lifetime, and gone after a process restart (the store lives only in memory).
/// </summary>
public sealed class AuthTicketStoreTests {
    private static readonly DateTimeOffset Start = new(2026, 12, 17, 8, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Issue_ProducesAFresh256BitUrlSafeSecretWithAnExpiry() {
        var clock = new ManualTimeProvider(Start);
        var store = new AuthTicketStore(clock, TimeSpan.FromSeconds(45));

        var first = store.Issue(7);
        var second = store.Issue(7);

        Assert.NotEqual(first.Value, second.Value);
        Assert.Equal(AuthTicketStore.TicketTextLength, first.Value.Length);
        Assert.Equal(256, AuthTicketStore.TicketEntropyBits);
        Assert.Equal(Start.AddSeconds(45), first.ExpiresAtUtc);
        Assert.Equal(Start.AddSeconds(45), second.ExpiresAtUtc);

        var decoded = Base64Url.DecodeFromChars(first.Value);
        Assert.Equal(AuthTicketStore.TicketSizeBytes, decoded.Length);
        Assert.All(first.Value, c => Assert.True(char.IsAsciiLetterOrDigit(c) || c == '-' || c == '_'));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Issue_RequiresAStoredAccountId(long accountId) {
        var store = new AuthTicketStore(new ManualTimeProvider(Start));

        Assert.Throws<ArgumentOutOfRangeException>(() => store.Issue(accountId));
    }

    [Fact]
    public void Lifetime_MustBePositive_AndTheCapMustAllowSomething() {
        Assert.Throws<ArgumentOutOfRangeException>(() => new AuthTicketStore(lifetime: TimeSpan.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() => new AuthTicketStore(lifetime: TimeSpan.FromSeconds(-1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new AuthTicketStore(maxOutstanding: 0));
    }

    [Fact]
    public void Redeem_ReturnsTheBoundAccount_AndTheTicketCannotBeUsedTwice() {
        var store = new AuthTicketStore(new ManualTimeProvider(Start));
        var issued = store.Issue(42);

        var first = store.Redeem(issued.Value);

        Assert.True(first.Succeeded);
        Assert.Equal(TicketRedemptionStatus.Redeemed, first.Status);
        Assert.Equal(42, first.AccountId);
        Assert.Equal(issued.ExpiresAtUtc, first.ExpiresAtUtc);
        Assert.Equal(0, store.OutstandingCount);

        var second = store.Redeem(issued.Value);
        Assert.False(second.Succeeded);
        Assert.Equal(TicketRedemptionStatus.Invalid, second.Status);
        Assert.Equal(0, second.AccountId);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not-a-ticket")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")] // 42 chars: one byte short
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")] // 44 chars: one byte long
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA+")] // standard base64, not base64url
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA/")] // standard base64, not base64url
    public void Redeem_RejectsMissingUnknownAndMalformedTickets(string? ticket) {
        var store = new AuthTicketStore(new ManualTimeProvider(Start));
        store.Issue(1);

        var result = store.Redeem(ticket);

        Assert.False(result.Succeeded);
        Assert.Equal(TicketRedemptionStatus.Invalid, result.Status);
        Assert.Equal(1, store.OutstandingCount);
    }

    [Fact]
    public void Redeem_RejectsUnknownButWellFormedTicket() {
        var store = new AuthTicketStore(new ManualTimeProvider(Start));

        var result = store.Redeem(Base64Url.EncodeToString(new byte[AuthTicketStore.TicketSizeBytes]));

        Assert.False(result.Succeeded);
        Assert.Equal(TicketRedemptionStatus.Invalid, result.Status);
        Assert.Equal(TicketRedemptionStatus.Invalid, store.Redeem("").Status);
    }

    [Fact]
    public void Redeem_AcceptsTheTicketRightBeforeExpiry_AndRefusesItAtExpiry() {
        var clock = new ManualTimeProvider(Start);
        var store = new AuthTicketStore(clock, TimeSpan.FromSeconds(30));
        var before = store.Issue(5);
        var at = store.Issue(6);

        clock.Advance(TimeSpan.FromSeconds(29));
        var accepted = store.Redeem(before.Value);
        Assert.True(accepted.Succeeded);
        Assert.Equal(5, accepted.AccountId);

        clock.Advance(TimeSpan.FromSeconds(1)); // exactly at the expiry instant of the second ticket
        var expired = store.Redeem(at.Value);
        Assert.False(expired.Succeeded);
        Assert.Equal(TicketRedemptionStatus.Expired, expired.Status);
        Assert.Equal(6, expired.AccountId);
        Assert.Equal(0, store.OutstandingCount);

        // An expired ticket is gone for good.
        Assert.Equal(TicketRedemptionStatus.Invalid, store.Redeem(at.Value).Status);
    }

    [Fact]
    public async Task Redeem_ConcurrentAttemptsOnOneTicket_HaveExactlyOneWinner() {
        var store = new AuthTicketStore(new ManualTimeProvider(Start));
        var issued = store.Issue(99);
        const int racers = 64;
        var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var results = new ConcurrentBag<TicketRedemption>();

        var tasks = Enumerable.Range(0, racers).Select(_ => Task.Run(async () => {
            await startGate.Task;
            results.Add(store.Redeem(issued.Value));
        })).ToArray();
        startGate.SetResult();
        await Task.WhenAll(tasks);

        Assert.Equal(racers, results.Count);
        Assert.Equal(1, results.Count(result => result.Succeeded));
        Assert.Equal(99, results.Single(result => result.Succeeded).AccountId);
        Assert.All(results.Where(result => !result.Succeeded), result => Assert.Equal(TicketRedemptionStatus.Invalid, result.Status));
        Assert.Equal(0, store.OutstandingCount);
    }

    [Fact]
    public void ARestartedStore_DoesNotKnowTicketsFromThePreviousProcess() {
        var clock = new ManualTimeProvider(Start);
        var beforeRestart = new AuthTicketStore(clock);
        var issued = beforeRestart.Issue(11);
        Assert.True(beforeRestart.Redeem(issued.Value).Succeeded);
        var unused = beforeRestart.Issue(11);

        var afterRestart = new AuthTicketStore(clock);

        Assert.Equal(0, afterRestart.OutstandingCount);
        Assert.Equal(TicketRedemptionStatus.Invalid, afterRestart.Redeem(unused.Value).Status);
        Assert.False(afterRestart.Redeem(unused.Value).Succeeded);
    }

    [Fact]
    public void Issue_CapsOutstandingTickets_ByEvictingTheEarliestExpiring() {
        var clock = new ManualTimeProvider(Start);
        var store = new AuthTicketStore(clock, TimeSpan.FromSeconds(60), maxOutstanding: 3);

        var first = store.Issue(1);
        clock.Advance(TimeSpan.FromSeconds(1));
        var second = store.Issue(2);
        clock.Advance(TimeSpan.FromSeconds(1));
        var third = store.Issue(3);
        clock.Advance(TimeSpan.FromSeconds(1));
        var fourth = store.Issue(4);

        Assert.Equal(3, store.OutstandingCount);
        Assert.Equal(TicketRedemptionStatus.Invalid, store.Redeem(first.Value).Status);
        Assert.True(store.Redeem(second.Value).Succeeded);
        Assert.True(store.Redeem(third.Value).Succeeded);
        Assert.True(store.Redeem(fourth.Value).Succeeded);
    }

    [Fact]
    public void Issue_PrunesExpiredTicketsBeforeCountingCapacity() {
        var clock = new ManualTimeProvider(Start);
        var store = new AuthTicketStore(clock, TimeSpan.FromSeconds(10), maxOutstanding: 2);

        var oldA = store.Issue(1);
        var oldB = store.Issue(2);
        clock.Advance(TimeSpan.FromSeconds(11));
        var freshA = store.Issue(3);
        var freshB = store.Issue(4);

        Assert.Equal(TicketRedemptionStatus.Invalid, store.Redeem(oldA.Value).Status);
        Assert.Equal(TicketRedemptionStatus.Invalid, store.Redeem(oldB.Value).Status);
        Assert.True(store.Redeem(freshA.Value).Succeeded);
        Assert.True(store.Redeem(freshB.Value).Succeeded);
    }

    [Fact]
    public void StoredTickets_AreKeyedByDigest_NeverByThePlaintextValue() {
        var store = new AuthTicketStore(new ManualTimeProvider(Start));
        var issued = store.Issue(3);

        var field = typeof(AuthTicketStore).GetField("tickets", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        var dictionary = Assert.IsAssignableFrom<System.Collections.IDictionary>(field!.GetValue(store));
        Assert.Single(dictionary.Keys.Cast<object>());
        var key = Assert.IsType<string>(dictionary.Keys.Cast<object>().Single());

        Assert.NotEqual(issued.Value, key);
        Assert.DoesNotContain(issued.Value, key, StringComparison.Ordinal);
        Assert.Equal(64, key.Length); // SHA-256 hex digest
        Assert.DoesNotContain(issued.Value, Convert.ToString(dictionary.Values.Cast<object>().Single()), StringComparison.Ordinal);
    }
}
