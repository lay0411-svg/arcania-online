using Server.Auth;
using Xunit;

namespace Server.Tests.Auth;

/// <summary>
/// The username and password policy: what is accepted, what is refused, and the one canonical form every lookup uses.
/// These rules are what stop one person from owning two accounts that look the same ("Admin" / "admin" / "ＡＤＭＩＮ").
/// </summary>
public sealed class AccountRulesTests {
    [Theory]
    [InlineData("  hero  ", "hero")]
    [InlineData("Hero", "Hero")]
    [InlineData("ＡＤＭＩＮ", "ADMIN")]
    public void Username_IsTrimmedAndUnicodeNormalizedButKeepsItsSpelling(string raw, string expectedStored) {
        Assert.True(AccountRules.TryNormalizeUsername(raw, out var stored, out _, out var error), error);
        Assert.Equal(expectedStored, stored);
    }

    [Theory]
    [InlineData("Hero", "hero")]
    [InlineData("  HERO  ", "hero")]
    [InlineData("ＡＤＭＩＮ", "admin")]
    [InlineData("하 늘", null)]
    public void Username_LookupKeyIsInvariantLowerCaseAndFoldsCompatibilityForms(string raw, string? expectedNormalized) {
        var accepted = AccountRules.TryNormalizeUsername(raw, out _, out var normalized, out _);

        if (expectedNormalized is null) {
            Assert.False(accepted, $"'{raw}' must be refused (inner whitespace)");
            return;
        }

        Assert.True(accepted);
        Assert.Equal(expectedNormalized, normalized);
    }

    [Fact]
    public void Username_AcceptsKoreanNames() {
        Assert.True(AccountRules.TryNormalizeUsername("경상현", out var stored, out var normalized, out var error), error);
        Assert.Equal("경상현", stored);
        Assert.Equal("경상현", normalized);
    }

    [Fact]
    public void Username_AcceptsDotsUnderscoresAndHyphensInsideTheName() {
        Assert.True(AccountRules.TryNormalizeUsername("g.s_h-1", out _, out var normalized, out var error), error);
        Assert.Equal("g.s_h-1", normalized);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Username_IsRequired(string? raw) {
        Assert.False(AccountRules.TryNormalizeUsername(raw, out _, out _, out var error));
        Assert.Equal("Username is required.", error);
    }

    [Theory]
    [InlineData("ab")]                                  // below the 3-character floor
    [InlineData("abcdefghijklmnopqrstuvwxy")]           // above the 24-character ceiling
    public void Username_LengthIsEnforced(string raw) {
        Assert.False(AccountRules.TryNormalizeUsername(raw, out _, out _, out var error));
        Assert.NotNull(error);
        Assert.Contains("characters long", error);
    }

    [Theory]
    [InlineData("bad name")]        // inner whitespace
    [InlineData("bad\tname")]       // tab
    [InlineData("bad\nname")]       // newline (also a control character)
    [InlineData("hacker!")]         // punctuation outside the allowed set
    [InlineData("<script>")]        // markup
    [InlineData("a@b.c")]           // '@' is not in the allowed set
    public void Username_RejectsWhitespaceControlCharactersAndDisallowedSymbols(string raw) {
        Assert.False(AccountRules.TryNormalizeUsername(raw, out _, out _, out var error));
        Assert.NotNull(error);
    }

    [Theory]
    [InlineData("...")]
    [InlineData("---")]
    [InlineData("___")]
    public void Username_MustContainALetterOrDigit(string raw) {
        Assert.False(AccountRules.TryNormalizeUsername(raw, out _, out _, out var error));
        Assert.Equal("Username must contain at least one letter or digit.", error);
    }

    [Fact]
    public void Password_AcceptsTheMinimumLengthExactly() {
        var minimum = new string('a', AccountRules.MinPasswordLength);
        Assert.True(AccountRules.TryValidatePassword(minimum, AccountRules.MinPasswordLength, out var error), error);
        Assert.Null(error);
    }

    [Fact]
    public void Password_RejectsOneCharacterBelowTheMinimum() {
        var tooShort = new string('a', AccountRules.MinPasswordLength - 1);
        Assert.False(AccountRules.TryValidatePassword(tooShort, AccountRules.MinPasswordLength, out var error));
        Assert.NotNull(error);
        Assert.Contains("at least", error);
    }

    [Fact]
    public void Password_RejectsMoreThanTheCeiling() {
        var tooLong = new string('a', AccountRules.MaxPasswordLength + 1);
        Assert.False(AccountRules.TryValidatePassword(tooLong, AccountRules.MinPasswordLength, out var error));
        Assert.NotNull(error);
        Assert.Contains("longer than", error);
    }

    [Theory]
    [InlineData("        ")]
    [InlineData("\t\t\t\t\t\t\t\t")]
    public void Password_RejectsWhitespaceOnly(string raw) {
        Assert.False(AccountRules.TryValidatePassword(raw, AccountRules.MinPasswordLength, out var error));
        Assert.Equal("Password cannot be only spaces.", error);
    }

    [Fact]
    public void Password_KeepsSurroundingSpacesBecauseTheyArePartOfTheSecret() {
        const string withSpaces = "  spaces matter  ";
        Assert.True(AccountRules.TryValidatePassword(withSpaces, AccountRules.MinPasswordLength, out var error), error);
        Assert.Null(error);
    }

    [Fact]
    public void Password_EmptyIsRequired() {
        Assert.False(AccountRules.TryValidatePassword(null, AccountRules.MinPasswordLength, out var error));
        Assert.Equal("Password is required.", error);
    }

    [Fact]
    public void Password_MinimumIsClampedUpToTheFloorAndDownToTheCeiling() {
        // A caller asking for a 1-character password still gets the 8-character floor (never weaker than policy).
        Assert.False(AccountRules.TryValidatePassword("short", 1, out _));

        // A caller asking for more than the ceiling cannot make every password unregisterable.
        Assert.True(AccountRules.TryValidatePassword(
            new string('a', AccountRules.MaxPasswordLength),
            AccountRules.MaxPasswordLength + 50,
            out var error), error);
    }
}
