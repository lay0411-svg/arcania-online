using Mmorpg.Network;
using Server.Admin;
using Server.Tests.Infrastructure;
using Xunit;

namespace Server.Tests;

/// <summary>
/// Authority rules for admin-only packets: which payloads need GM, and who counts as GM. The companion
/// <see cref="GmPacketSecurityTests"/> proves the rules are actually enforced inside the world.
/// </summary>
public sealed class GmAccessTests {
    private static readonly ClientMessage.PayloadOneofCase[] adminPayloadList = {
        ClientMessage.PayloadOneofCase.ChangePlayerAttackDamageRequest,
        ClientMessage.PayloadOneofCase.ChangePlayerAttackRangeRequest,
        ClientMessage.PayloadOneofCase.ChangePlayerAttackSpeedRequest,
        ClientMessage.PayloadOneofCase.ChangePlayerAttackStunDurationRequest,
        ClientMessage.PayloadOneofCase.ChangePlayerCastSpeedRequest,
        ClientMessage.PayloadOneofCase.ChangePlayerMovementSpeedRequest,
        ClientMessage.PayloadOneofCase.PlayerTeleportRequested,
        ClientMessage.PayloadOneofCase.CreateItemRequest,
        ClientMessage.PayloadOneofCase.SummonMonsterRequested,
        ClientMessage.PayloadOneofCase.KillAllMonstersRequested,
        ClientMessage.PayloadOneofCase.SummonNpcRequest,
        ClientMessage.PayloadOneofCase.KillAllNpcsRequest,
        ClientMessage.PayloadOneofCase.MakeServerCellOccupiedRequest,
        ClientMessage.PayloadOneofCase.WeatherChangeRequest,
    };

    public static TheoryData<ClientMessage.PayloadOneofCase> AdminPayloads {
        get {
            var theoryData = new TheoryData<ClientMessage.PayloadOneofCase>();
            foreach (var payloadCase in adminPayloadList) {
                theoryData.Add(payloadCase);
            }

            return theoryData;
        }
    }

    public static TheoryData<ClientMessage.PayloadOneofCase> NormalPlayPayloads => new() {
        ClientMessage.PayloadOneofCase.PingRequest,
        ClientMessage.PayloadOneofCase.RequestMovement,
        ClientMessage.PayloadOneofCase.PlayerMovementStateChangeRequest,
        ClientMessage.PayloadOneofCase.PlayerAttackModeChangeRequest,
        ClientMessage.PayloadOneofCase.ChangePlayerIdleDirectionRequest,
        ClientMessage.PayloadOneofCase.ChangePlayerAttackTypeRequest,
        ClientMessage.PayloadOneofCase.ChangePlayerAllowDashAttackRequest,
        ClientMessage.PayloadOneofCase.ChangePlayerAppearanceRequest,
        ClientMessage.PayloadOneofCase.MoveItemInBagRequest,
        ClientMessage.PayloadOneofCase.EquipItemRequest,
        ClientMessage.PayloadOneofCase.UnequipItemRequest,
        ClientMessage.PayloadOneofCase.ConsumeItemRequest,
        ClientMessage.PayloadOneofCase.PlayerItemDropRequested,
        ClientMessage.PayloadOneofCase.PlayerItemPickupRequested,
        ClientMessage.PayloadOneofCase.PlayerPickupRequested,
        ClientMessage.PayloadOneofCase.PlayerBowStanceRequested,
        ClientMessage.PayloadOneofCase.PlayerAttackedMonsterRequest,
        ClientMessage.PayloadOneofCase.PlayerAttackedPlayerRequest,
        ClientMessage.PayloadOneofCase.SpellCastStartRequest,
        ClientMessage.PayloadOneofCase.SpellCastCancelRequest,
        ClientMessage.PayloadOneofCase.SpellCastRequest,
        ClientMessage.PayloadOneofCase.PlayerResurrectedRequest,
        ClientMessage.PayloadOneofCase.WorldChangeRequest,
        ClientMessage.PayloadOneofCase.ChatMessageSendRequest,
    };

    [Theory]
    [MemberData(nameof(AdminPayloads))]
    public void AdminPayloads_RequireGm(ClientMessage.PayloadOneofCase payloadCase) {
        Assert.True(GmAccess.RequiresAdmin(payloadCase), $"{payloadCase} must be restricted to GM sessions.");
    }

    [Theory]
    [MemberData(nameof(NormalPlayPayloads))]
    public void NormalGameplayPayloads_DoNotRequireGm(ClientMessage.PayloadOneofCase payloadCase) {
        Assert.False(GmAccess.RequiresAdmin(payloadCase), $"{payloadCase} is normal gameplay and must stay open to players.");
    }

    [Fact]
    public void AdminPayloadList_MatchesExpectedPackets() {
        Assert.Equal(
            adminPayloadList.OrderBy(payload => payload),
            GmAccess.AdminPayloadCases.OrderBy(payload => payload));
    }

    [Fact]
    public void IsGm_WithoutAllowlist_IsFalse() {
        Assert.False(GmAccess.IsGm(null, "any-network-id"));
        Assert.False(GmAccess.IsGm(new AdminConfig(), "any-network-id"));
        Assert.False(GmAccess.IsGm(new AdminConfig(Array.Empty<string>()), "any-network-id"));
    }

    [Theory]
    [InlineData("gm-player")]
    [InlineData("GM-PLAYER")]
    [InlineData("  gm-player  ")]
    public void IsGm_MatchesAllowlistEntry_IgnoringCaseAndWhitespace(string candidate) {
        Assert.True(GmAccess.IsGm(new AdminConfig(new[] { "gm-player" }), candidate));
    }

    [Theory]
    [InlineData("other-player")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void IsGm_RejectsOtherOrEmptyIds(string? candidate) {
        Assert.False(GmAccess.IsGm(new AdminConfig(new[] { "gm-player" }), candidate));
    }

    [Fact]
    public void SettingsJson_DeclaresEmptyGmAllowlistByDefault() {
        var settings = TestRepository.LoadConfig<SettingsConfig>("Settings.json");
        Assert.NotNull(settings.Admin);
        Assert.NotNull(settings.Admin!.GmNetworkIds);
        Assert.Empty(settings.Admin.GmNetworkIds!);
        Assert.False(GmAccess.IsGm(settings.Admin, "some-client-network-id"));
    }
}
