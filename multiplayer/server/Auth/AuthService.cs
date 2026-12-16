using System.Security.Cryptography;
using Server.Persistence;

namespace Server.Auth;

/// <summary>
/// Default <see cref="IAuthService"/>: policy checks from <see cref="AccountRules"/>, hashing from
/// <see cref="IPasswordHasher"/>, storage from <see cref="IAccountRepository"/>, time from <see cref="TimeProvider"/>.
/// </summary>
/// <remarks>
/// <para>
/// Two properties are load-bearing for security and easy to lose in a refactor:
/// </para>
/// <list type="number">
/// <item><b>Every rejected login looks the same.</b> Unknown account, wrong password, and a username that does not even
/// parse all return <see cref="LoginError.InvalidCredentials"/> with the same message.</item>
/// <item><b>Every rejected login costs the same.</b> When there is no stored hash to check, the service still verifies the
/// supplied password against a throwaway hash, so an attacker cannot tell "account exists" from "account missing" by
/// response time.</item>
/// </list>
/// <para>
/// Registration always creates <see cref="AccountRole.Player"/>: self-service signup must not be able to ask for GM
/// authority, and Phase 1-4 will grant roles from the server side.
/// </para>
/// </remarks>
public sealed class AuthService : IAuthService {
    private readonly IAccountRepository accounts;
    private readonly IPasswordHasher passwordHasher;
    private readonly TimeProvider clock;
    private readonly int minimumPasswordLength;

    // A hash of a random password that no one knows. Only its cost matters: verifying against it keeps "no such account"
    // as slow as "wrong password". Created on first use so building an AuthService stays cheap.
    private readonly Lazy<string> timingEqualizerHash;

    /// <summary>Creates the service.</summary>
    /// <param name="accounts">Account store; <see cref="IAccountRepository.InitializeAsync"/> must have been awaited first.</param>
    /// <param name="passwordHasher">Hasher used for new hashes and for verification.</param>
    /// <param name="clock">Clock for creation/login timestamps; tests pass a controllable one.</param>
    /// <param name="minimumPasswordLength">Password floor from <c>auth.passwordMinLength</c>; clamped to <see cref="AccountRules.MinPasswordLength"/>..<see cref="AccountRules.MaxPasswordLength"/>.</param>
    public AuthService(
        IAccountRepository accounts,
        IPasswordHasher passwordHasher,
        TimeProvider clock,
        int minimumPasswordLength = AccountRules.MinPasswordLength) {
        ArgumentNullException.ThrowIfNull(accounts);
        ArgumentNullException.ThrowIfNull(passwordHasher);
        ArgumentNullException.ThrowIfNull(clock);

        this.accounts = accounts;
        this.passwordHasher = passwordHasher;
        this.clock = clock;
        this.minimumPasswordLength = Math.Clamp(minimumPasswordLength, AccountRules.MinPasswordLength, AccountRules.MaxPasswordLength);
        timingEqualizerHash = new Lazy<string>(
            () => passwordHasher.Hash(Convert.ToHexString(RandomNumberGenerator.GetBytes(32))));
    }

    /// <summary>Effective password floor this service enforces.</summary>
    public int MinimumPasswordLength => minimumPasswordLength;

    /// <inheritdoc />
    public async Task<RegisterResult> RegisterAsync(string? username, string? password, CancellationToken cancellationToken = default) {
        if (!AccountRules.TryNormalizeUsername(username, out var displayName, out var normalizedName, out var usernameError)) {
            return RegisterResult.Failure(RegisterError.InvalidUsername, usernameError ?? "Invalid username.");
        }

        if (!AccountRules.TryValidatePassword(password, minimumPasswordLength, out var passwordError)) {
            return RegisterResult.Failure(RegisterError.WeakPassword, passwordError ?? "Invalid password.");
        }

        // Friendly answer for the common case; the unique index below is what actually guarantees one owner per name.
        var existing = await accounts.FindByNormalizedUsernameAsync(normalizedName, cancellationToken);
        if (existing is not null) {
            return RegisterResult.Failure(RegisterError.UsernameTaken, AuthMessages.UsernameTaken);
        }

        var now = clock.GetUtcNow();
        var passwordHash = passwordHasher.Hash(password!);

        try {
            var stored = await accounts.CreateAsync(
                new NewAccount(displayName, normalizedName, passwordHash, AccountRole.Player, now),
                cancellationToken);
            return RegisterResult.Success(stored.ToAccount());
        } catch (DuplicateUsernameException) {
            // Lost a race with another registration of the same name; same answer as the check above.
            return RegisterResult.Failure(RegisterError.UsernameTaken, AuthMessages.UsernameTaken);
        }
    }

    /// <inheritdoc />
    public async Task<LoginResult> LoginAsync(string? username, string? password, CancellationToken cancellationToken = default) {
        var candidatePassword = password ?? string.Empty;

        if (!AccountRules.TryNormalizeUsername(username, out _, out var normalizedName, out _)) {
            BurnPasswordCheck(candidatePassword);
            return LoginResult.InvalidCredentials();
        }

        var stored = await accounts.FindByNormalizedUsernameAsync(normalizedName, cancellationToken);
        if (stored is null) {
            BurnPasswordCheck(candidatePassword);
            return LoginResult.InvalidCredentials();
        }

        var verification = passwordHasher.Verify(candidatePassword, stored.PasswordHash);
        if (verification == PasswordVerificationResult.Failed) {
            return LoginResult.InvalidCredentials();
        }

        var now = clock.GetUtcNow();
        if (verification == PasswordVerificationResult.SuccessRehashNeeded) {
            // The stored hash predates the current cost/algorithm: upgrade it while the plaintext is in hand.
            var upgraded = passwordHasher.Hash(candidatePassword);
            await accounts.UpdatePasswordHashAsync(stored.AccountId, upgraded, now, cancellationToken);
        }

        await accounts.UpdateLastLoginAsync(stored.AccountId, now, cancellationToken);
        return LoginResult.Success(stored.ToAccount() with { LastLoginAtUtc = now });
    }

    private void BurnPasswordCheck(string password) {
        passwordHasher.Verify(password, timingEqualizerHash.Value);
    }
}
