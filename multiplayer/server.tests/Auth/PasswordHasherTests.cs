using Server.Auth;
using Server.Tests.Infrastructure;
using Xunit;

namespace Server.Tests.Auth;

/// <summary>
/// The password hasher: no plaintext, a fresh salt every time, a self-describing encoded hash, constant-time comparison,
/// and a rehash signal when a stored hash is below the current cost.
/// </summary>
/// <remarks>
/// The comparison itself is <c>CryptographicOperations.FixedTimeEquals</c> inside <see cref="Pbkdf2PasswordHasher"/>, which
/// no assertion can observe from outside; timing measurements on a shared build machine are noise. These tests pin the
/// observable contract that matters — a hash differing in its last byte is rejected exactly like one differing in its
/// first, and a malformed or foreign hash never throws — so a future switch to a short-circuiting <c>SequenceEqual</c>
/// shows up as a review finding on this class rather than as a silent regression.
/// </remarks>
public sealed class PasswordHasherTests {
    private const string Password = "Tr0ub4dor&3-long";

    [Fact]
    public void Hash_EmbedsAlgorithmVersionIterationsAndSaltAndNeverThePlaintext() {
        var encoded = AuthTestDefaults.Hasher.Hash(Password);

        Assert.StartsWith($"$pbkdf2-sha512$v1$i={AuthTestDefaults.Hasher.Iterations}$", encoded);
        Assert.DoesNotContain(Password, encoded, StringComparison.Ordinal);

        var parts = encoded.Split('$');
        Assert.Equal(6, parts.Length);
        Assert.Equal(Pbkdf2PasswordHasher.SaltSizeBytes, Convert.FromBase64String(parts[4]).Length);
        Assert.Equal(Pbkdf2PasswordHasher.HashSizeBytes, Convert.FromBase64String(parts[5]).Length);
        Assert.True(Pbkdf2PasswordHasher.TryReadIterations(encoded, out var iterations));
        Assert.Equal(AuthTestDefaults.Hasher.Iterations, iterations);
    }

    [Fact]
    public void Hash_UsesAFreshRandomSaltEveryTime() {
        var first = AuthTestDefaults.Hasher.Hash(Password);
        var second = AuthTestDefaults.Hasher.Hash(Password);

        Assert.NotEqual(first, second);

        var firstSalt = Convert.FromBase64String(first.Split('$')[4]);
        var secondSalt = Convert.FromBase64String(second.Split('$')[4]);
        Assert.NotEqual(firstSalt, secondSalt);

        // Both are valid for the same password: the salt, not the password, makes them different.
        Assert.Equal(PasswordVerificationResult.Success, AuthTestDefaults.Hasher.Verify(Password, first));
        Assert.Equal(PasswordVerificationResult.Success, AuthTestDefaults.Hasher.Verify(Password, second));
    }

    [Fact]
    public void Verify_AcceptsTheCorrectPassword() {
        var encoded = AuthTestDefaults.Hasher.Hash(Password);
        Assert.Equal(PasswordVerificationResult.Success, AuthTestDefaults.Hasher.Verify(Password, encoded));
    }

    [Theory]
    [InlineData("Tr0ub4dor&3-lon")]     // one character short
    [InlineData("Tr0ub4dor&3-long ")]   // trailing space is significant
    [InlineData("tr0ub4dor&3-long")]    // case matters
    [InlineData("")]
    public void Verify_RejectsAnyDifferentPassword(string candidate) {
        var encoded = AuthTestDefaults.Hasher.Hash(Password);
        Assert.Equal(PasswordVerificationResult.Failed, AuthTestDefaults.Hasher.Verify(candidate, encoded));
    }

    [Fact]
    public void Verify_RejectsATamperedHashEvenAtTheSameLength() {
        var encoded = AuthTestDefaults.Hasher.Hash(Password);
        var parts = encoded.Split('$');
        var derived = Convert.FromBase64String(parts[5]);
        derived[^1] ^= 0xFF;
        var tampered = $"${parts[1]}${parts[2]}${parts[3]}${parts[4]}${Convert.ToBase64String(derived)}";

        Assert.Equal(PasswordVerificationResult.Failed, AuthTestDefaults.Hasher.Verify(Password, tampered));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("plaintext-password")]
    [InlineData("$argon2id$v=19$m=65536,t=3,p=1$c2FsdA==$aGFzaA==")]
    [InlineData("$pbkdf2-sha512$v2$i=210000$c2FsdA==$aGFzaA==")]
    [InlineData("$pbkdf2-sha512$v1$i=1000$c2FsdA==$aGFzaA==")]         // below the accepted floor
    [InlineData("$pbkdf2-sha512$v1$i=999999999$c2FsdA==$aGFzaA==")]    // above the accepted ceiling
    [InlineData("$pbkdf2-sha512$v1$i=210000$not-base64$not-base64")]
    [InlineData("$pbkdf2-sha512$v1$i=210000$c2FsdA==$aGFzaA==")]       // salt and hash are placeholders, not real keys
    [InlineData("$pbkdf2-sha512$v1$i=abc$c2FsdA==$aGFzaA==")]
    public void Verify_TreatsMalformedOrForeignHashesAsAFailureInsteadOfThrowing(string? encoded) {
        Assert.Equal(PasswordVerificationResult.Failed, AuthTestDefaults.Hasher.Verify(Password, encoded));
    }

    [Fact]
    public void Verify_AsksForARehashWhenTheStoredHashIsBelowTheCurrentCost() {
        var oldHasher = new Pbkdf2PasswordHasher(Pbkdf2PasswordHasher.MinimumIterations);
        var stored = oldHasher.Hash(Password);

        var currentHasher = new Pbkdf2PasswordHasher(Pbkdf2PasswordHasher.MinimumIterations + 1000);
        Assert.Equal(PasswordVerificationResult.SuccessRehashNeeded, currentHasher.Verify(Password, stored));

        // An equal-cost hash needs no work.
        Assert.Equal(PasswordVerificationResult.Success, oldHasher.Verify(Password, stored));
    }

    [Fact]
    public void Constructor_RefusesCostsBelowTheProjectFloor() {
        Assert.Throws<ArgumentOutOfRangeException>(() => new Pbkdf2PasswordHasher(Pbkdf2PasswordHasher.MinimumIterations - 1));
    }

    [Fact]
    public void Default_UsesTheProductionCost() {
        Assert.Equal(Pbkdf2PasswordHasher.DefaultIterations, Pbkdf2PasswordHasher.Default.Iterations);
        Assert.True(Pbkdf2PasswordHasher.Default.Iterations >= 210_000);
    }
}
