using Server.Auth;
using Server.Persistence;
using Server.Tests.Infrastructure;
using Xunit;

namespace Server.Tests.Auth;

/// <summary>
/// Registration and login end to end against a real SQLite file: the account lands in the store as a Player with a hash
/// instead of a password, duplicates are refused across case/Unicode variants, and every rejected login answers with one
/// generic message without touching the stored row.
/// </summary>
public sealed class AuthServiceTests {
    private const string Password = AuthTestDefaults.Password;

    private static async Task<(AuthService Service, SqliteAccountRepository Repository, ManualTimeProvider Clock)> CreateServiceAsync(
        TempAccountDatabase database,
        IPasswordHasher? hasher = null) {
        var repository = await database.CreateInitializedRepositoryAsync();
        var clock = new ManualTimeProvider(AuthTestDefaults.StartUtc);
        return (new AuthService(repository, hasher ?? AuthTestDefaults.Hasher, clock), repository, clock);
    }

    [Fact]
    public async Task Register_CreatesAPlayerAccountWithASafeDefaultRole() {
        using var database = new TempAccountDatabase();
        var (service, _, _) = await CreateServiceAsync(database);

        var result = await service.RegisterAsync("  Hyeon  ", Password);

        Assert.True(result.Succeeded, result.Message);
        Assert.Null(result.Message);
        Assert.Equal(RegisterError.None, result.Error);
        Assert.NotNull(result.Account);
        Assert.True(result.Account.AccountId > 0);
        Assert.Equal("Hyeon", result.Account.Username);
        Assert.Equal(AccountRole.Player, result.Account.Role);
        Assert.False(result.Account.IsGm);
        Assert.Equal(AuthTestDefaults.StartUtc, result.Account.CreatedAtUtc);
        Assert.Null(result.Account.LastLoginAtUtc);
    }

    [Fact]
    public async Task Register_StoresAVersionedHashAndNeverThePassword() {
        using var database = new TempAccountDatabase();
        var (service, repository, _) = await CreateServiceAsync(database);

        await service.RegisterAsync("Hero", Password);

        var stored = await repository.FindByNormalizedUsernameAsync("hero");
        Assert.NotNull(stored);
        Assert.NotEqual(Password, stored.PasswordHash);
        Assert.DoesNotContain(Password, stored.PasswordHash, StringComparison.Ordinal);
        Assert.StartsWith("$pbkdf2-sha512$v1$i=", stored.PasswordHash);
        Assert.Equal(PasswordVerificationResult.Success, AuthTestDefaults.Hasher.Verify(Password, stored.PasswordHash));
    }

    [Theory]
    [InlineData("Hero")]          // identical
    [InlineData("HERO")]          // different case
    [InlineData("  hero  ")]      // surrounding whitespace
    [InlineData("ＨＥＲＯ")]        // full-width compatibility forms
    public async Task Register_RefusesADuplicateUsernameRegardlessOfCaseOrUnicodeForm(string second) {
        using var database = new TempAccountDatabase();
        var (service, _, _) = await CreateServiceAsync(database);
        await service.RegisterAsync("hero", Password);

        var result = await service.RegisterAsync(second, Password);

        Assert.False(result.Succeeded);
        Assert.Equal(RegisterError.UsernameTaken, result.Error);
        Assert.Null(result.Account);
        Assert.Equal(AuthMessages.UsernameTaken, result.Message);
    }

    [Theory]
    [InlineData("ab")]
    [InlineData("bad name")]
    [InlineData("hacker!")]
    [InlineData("   ")]
    [InlineData(null)]
    public async Task Register_RefusesAnInvalidUsername(string? username) {
        using var database = new TempAccountDatabase();
        var (service, repository, _) = await CreateServiceAsync(database);

        var result = await service.RegisterAsync(username, Password);

        Assert.False(result.Succeeded);
        Assert.Equal(RegisterError.InvalidUsername, result.Error);
        Assert.NotNull(result.Message);
        Assert.Null(await repository.FindByNormalizedUsernameAsync("ab"));
    }

    [Theory]
    [InlineData("short")]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("        ")]
    public async Task Register_RefusesAWeakPassword(string? password) {
        using var database = new TempAccountDatabase();
        var (service, repository, _) = await CreateServiceAsync(database);

        var result = await service.RegisterAsync("Hero", password);

        Assert.False(result.Succeeded);
        Assert.Equal(RegisterError.WeakPassword, result.Error);
        Assert.Null(await repository.FindByNormalizedUsernameAsync("hero"));
    }

    [Fact]
    public async Task Register_HonoursARaisedPasswordFloor() {
        using var database = new TempAccountDatabase();
        var repository = await database.CreateInitializedRepositoryAsync();
        var service = new AuthService(repository, AuthTestDefaults.Hasher, new ManualTimeProvider(AuthTestDefaults.StartUtc), minimumPasswordLength: 16);

        var tooShort = await service.RegisterAsync("Hero", "thirteenchars");
        var longEnough = await service.RegisterAsync("Hero", "seventeen-chars!!");

        Assert.Equal(RegisterError.WeakPassword, tooShort.Error);
        Assert.Equal(16, service.MinimumPasswordLength);
        Assert.True(longEnough.Succeeded, longEnough.Message);
    }

    [Fact]
    public async Task Login_SucceedsAndStampsTheLoginTime() {
        using var database = new TempAccountDatabase();
        var (service, repository, clock) = await CreateServiceAsync(database);
        await service.RegisterAsync("Hero", Password);
        clock.Advance(TimeSpan.FromHours(3));

        var result = await service.LoginAsync("Hero", Password);

        Assert.True(result.Succeeded, result.Message);
        Assert.NotNull(result.Account);
        Assert.Equal("Hero", result.Account.Username);
        Assert.Equal(clock.UtcNow, result.Account.LastLoginAtUtc);

        var stored = await repository.FindByNormalizedUsernameAsync("hero");
        Assert.NotNull(stored);
        Assert.Equal(clock.UtcNow, stored.LastLoginAtUtc);
    }

    [Theory]
    [InlineData("hero")]
    [InlineData("HERO")]
    [InlineData("  Hero ")]
    [InlineData("Ｈｅｒｏ")]
    public async Task Login_AcceptsTheUsernameInAnyCaseOrCompatibilityForm(string attempt) {
        using var database = new TempAccountDatabase();
        var (service, _, _) = await CreateServiceAsync(database);
        await service.RegisterAsync("Hero", Password);

        var result = await service.LoginAsync(attempt, Password);

        Assert.True(result.Succeeded, result.Message);
    }

    [Fact]
    public async Task Login_RefusesAWrongPasswordWithTheGenericMessage() {
        using var database = new TempAccountDatabase();
        var (service, repository, _) = await CreateServiceAsync(database);
        await service.RegisterAsync("Hero", Password);

        var result = await service.LoginAsync("Hero", "not-the-password");

        Assert.False(result.Succeeded);
        Assert.Equal(LoginError.InvalidCredentials, result.Error);
        Assert.Equal(AuthMessages.InvalidCredentials, result.Message);
        Assert.Null(result.Account);

        var stored = await repository.FindByNormalizedUsernameAsync("hero");
        Assert.NotNull(stored);
        Assert.Null(stored.LastLoginAtUtc);
    }

    [Fact]
    public async Task Login_RefusesAnUnknownAccountWithTheSameMessageAsAWrongPassword() {
        using var database = new TempAccountDatabase();
        var (service, _, _) = await CreateServiceAsync(database);
        await service.RegisterAsync("Hero", Password);

        var unknown = await service.LoginAsync("Somebody", Password);
        var wrongPassword = await service.LoginAsync("Hero", "not-the-password");

        Assert.False(unknown.Succeeded);
        Assert.Equal(LoginError.InvalidCredentials, unknown.Error);
        Assert.Equal(wrongPassword.Message, unknown.Message);
        Assert.Equal(wrongPassword.Error, unknown.Error);
    }

    [Theory]
    [InlineData("ab")]        // too short to be a username at all
    [InlineData("bad name")]  // invalid characters
    [InlineData("   ")]
    [InlineData(null)]
    public async Task Login_RefusesAnUnparseableUsernameWithTheSameGenericMessage(string? username) {
        using var database = new TempAccountDatabase();
        var (service, _, _) = await CreateServiceAsync(database);

        var result = await service.LoginAsync(username, Password);

        Assert.False(result.Succeeded);
        Assert.Equal(LoginError.InvalidCredentials, result.Error);
        Assert.Equal(AuthMessages.InvalidCredentials, result.Message);
    }

    [Fact]
    public async Task Login_RefusesAMissingPasswordWithoutThrowing() {
        using var database = new TempAccountDatabase();
        var (service, _, _) = await CreateServiceAsync(database);
        await service.RegisterAsync("Hero", Password);

        var result = await service.LoginAsync("Hero", null);

        Assert.False(result.Succeeded);
        Assert.Equal(LoginError.InvalidCredentials, result.Error);
    }

    [Fact]
    public async Task Login_UpgradesAStoredHashThatUsesAnOlderCost() {
        using var database = new TempAccountDatabase();
        var oldHasher = new Pbkdf2PasswordHasher(Pbkdf2PasswordHasher.MinimumIterations);
        var currentHasher = new Pbkdf2PasswordHasher(Pbkdf2PasswordHasher.MinimumIterations + 1000);

        var repository = await database.CreateInitializedRepositoryAsync();
        var oldService = new AuthService(repository, oldHasher, new ManualTimeProvider(AuthTestDefaults.StartUtc));
        await oldService.RegisterAsync("Hero", Password);

        var currentService = new AuthService(repository, currentHasher, new ManualTimeProvider(AuthTestDefaults.StartUtc));
        var result = await currentService.LoginAsync("Hero", Password);

        Assert.True(result.Succeeded, result.Message);
        var stored = await repository.FindByNormalizedUsernameAsync("hero");
        Assert.NotNull(stored);
        Assert.True(Pbkdf2PasswordHasher.TryReadIterations(stored.PasswordHash, out var iterations));
        Assert.Equal(currentHasher.Iterations, iterations);
        Assert.Equal(PasswordVerificationResult.Success, currentHasher.Verify(Password, stored.PasswordHash));
    }

    [Fact]
    public async Task Register_ConcurrentAttemptsForTheSameName_ProduceExactlyOneAccount() {
        using var database = new TempAccountDatabase();
        var (service, repository, _) = await CreateServiceAsync(database);

        // Both callers pass the pre-check before either inserts; the unique index is what decides.
        var attempts = await Task.WhenAll(
            service.RegisterAsync("Racer", Password),
            service.RegisterAsync("racer", Password));

        Assert.Single(attempts, result => result.Succeeded);
        Assert.Single(attempts, result => result.Error == RegisterError.UsernameTaken);
        Assert.NotNull(await repository.FindByNormalizedUsernameAsync("racer"));
    }

    [Fact]
    public async Task Login_DoesNotCreateRowsForUnknownAccounts() {
        using var database = new TempAccountDatabase();
        var (service, repository, _) = await CreateServiceAsync(database);

        var result = await service.LoginAsync("Ghost", Password);

        Assert.False(result.Succeeded);
        Assert.Null(await repository.FindByNormalizedUsernameAsync("ghost"));
    }
}
