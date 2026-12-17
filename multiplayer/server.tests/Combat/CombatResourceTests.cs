using Mmorpg.Network;
using Server;
using Server.Characters;
using Server.Leveling;
using Server.Tests.Infrastructure;
using Server.World.Game;
using Xunit;

namespace Server.Tests.Combat;

/// <summary>
/// Phase 2-2 combat resources: the spell MP price from <c>Spells.json</c>, the exactly-once server-side deduction at a
/// successful cast resolution, refusals that cost nothing, potion restores from <c>Items.json</c> with clamping and the
/// "never spend an item for nothing" rules, level attack and defense as they land on monsters and players, kill-reward
/// attribution with more than one attacker, and persistence of every number involved.
/// </summary>
public sealed class CombatResourceTests {
    // Item ids from Config/Items.json used by the potion tests.
    private const int RedPotionId = 36;
    private const int BigRedPotionId = 164;
    private const int BluePotionId = 165;
    private const int GreenPotionId = 167;
    private const long PotionUid = 9_000_001;

    // 1) Config: prices and restores are data ------------------------------------

    [Fact]
    public void PackagedSpells_PriceEverySpellWithinTheServerCeiling() {
        var spells = ServerTestData.Instance.SpellsById;

        Assert.Equal(26, spells.Count);
        Assert.All(spells.Values, spell => {
            Assert.NotNull(spell.MpCost);
            Assert.InRange(spell.MpCost!.Value, 1, Config.MaxSpellMpCost);
        });

        // The cheap starter bolt, a mid-tier area spell, a buff and the most expensive spell.
        Assert.Equal(8, spells[0].MpCost);
        Assert.Equal(28, spells[9].MpCost);
        Assert.Equal(30, spells[24].MpCost);
        Assert.Equal(60, spells[23].MpCost);
    }

    [Fact]
    public void PackagedPotions_DeclareTheirRestoreAmounts() {
        var items = ServerTestData.Instance.ItemsById;

        Assert.Equal(150, items[RedPotionId].RestoreHp);
        Assert.Null(items[RedPotionId].RestoreMp);
        Assert.Equal(400, items[BigRedPotionId].RestoreHp);
        Assert.Equal(40, items[BluePotionId].RestoreMp);
        Assert.Null(items[BluePotionId].RestoreHp);
        Assert.Equal(200, items[308].RestoreMp);

        // Stamina potions and food have no modelled effect, so they declare no restore and the server refuses to spend them.
        Assert.Null(items[GreenPotionId].RestoreHp);
        Assert.Null(items[GreenPotionId].RestoreMp);
        Assert.Null(items[169].RestoreHp);
        Assert.Null(items[169].RestoreMp);
    }

    [Fact]
    public void SpellCatalog_RejectsANegativeOrAbsurdMpCost() {
        var negative = Assert.Throws<InvalidOperationException>(() =>
            Config.BuildSpellCatalog(new[] {
                new SpellConfig(Id: 0, Name: "Broken", DamageType: (int)DamageType.SingleCell, MpCost: -1),
            }));
        Assert.Contains("mpCost", negative.Message);

        var absurd = Assert.Throws<InvalidOperationException>(() =>
            Config.BuildSpellCatalog(new[] {
                new SpellConfig(Id: 0, Name: "Broken", DamageType: (int)DamageType.SingleCell, MpCost: Config.MaxSpellMpCost + 1),
            }));
        Assert.Contains("mpCost", absurd.Message);
    }

    [Fact]
    public void ItemCatalog_RejectsRestoreAmountsOnItemsThatCannotRestore() {
        var negative = Assert.Throws<InvalidOperationException>(() =>
            Config.BuildItemCatalog(new[] {
                new ItemConfig(Id: 1, Name: "Broken", ItemType: "misc", Consumable: true, RestoreHp: -5),
            }));
        Assert.Contains("restoreHp", negative.Message);

        var notConsumable = Assert.Throws<InvalidOperationException>(() =>
            Config.BuildItemCatalog(new[] {
                new ItemConfig(Id: 1, Name: "Sword", ItemType: "weapon", RestoreHp: 100),
            }));
        Assert.Contains("consumable", notConsumable.Message);
    }

    [Fact]
    public void InitialState_TellsTheClientPricesAndRestores() {
        using var world = new TestWorld();
        var session = world.JoinPlayer("Hyeon");

        var initial = Assert.IsType<InitialState>(session.Single<InitialState>());
        var energyBolt = Assert.Single(initial.Spells, spell => spell.Id == 0);
        Assert.Equal(8, energyBolt.MpCost);
        Assert.All(initial.Spells, spell => Assert.True(spell.MpCost > 0));

        var redPotion = Assert.Single(initial.ItemsDirectory, item => item.Id == RedPotionId);
        Assert.Equal(150, redPotion.RestoreHp);
        Assert.False(redPotion.HasRestoreMp);

        var bluePotion = Assert.Single(initial.ItemsDirectory, item => item.Id == BluePotionId);
        Assert.Equal(40, bluePotion.RestoreMp);
        Assert.False(bluePotion.HasRestoreHp);

        var greenPotion = Assert.Single(initial.ItemsDirectory, item => item.Id == GreenPotionId);
        Assert.False(greenPotion.HasRestoreHp);
        Assert.False(greenPotion.HasRestoreMp);
    }

    // 2) Spell MP: charged once, only on a successful cast -----------------------

    [Fact]
    public void SuccessfulCast_SpendsTheConfiguredMpExactlyOnceAndTellsTheClient() {
        using var world = new TestWorld();
        var caster = world.JoinPlayer("caster", isGm: true);
        var player = world.Player(caster);
        SetCastSpeed(world, caster, 250);
        Assert.Equal(100, player.Mp);

        StartCast(world, caster, spellId: 0);
        world.Advance(400);
        caster.ClearMessages();
        ReleaseCast(world, caster, player.PosX, player.PosY);

        Assert.Equal(92, player.Mp);
        Assert.DoesNotContain(caster.Messages, message => message.PayloadCase == ServerMessage.PayloadOneofCase.SpellCastFailed);
        var update = Assert.Single(caster.All<HpUpdated>());
        Assert.Equal(92, update.Mp);
        Assert.Equal(100, update.MaxMp);

        // A replayed release of the same cast finds no pending spell: it is refused and must not charge a second time.
        caster.ClearMessages();
        ReleaseCast(world, caster, player.PosX, player.PosY);
        Assert.Equal(92, player.Mp);
        Assert.NotNull(caster.Single<SpellCastFailed>());
        Assert.Equal(SpellCastFailReason.Unspecified, caster.Single<SpellCastFailed>()!.Reason);
    }

    [Fact]
    public void BuffCast_AlsoSpendsItsMp() {
        using var world = new TestWorld();
        var caster = world.JoinPlayer("caster", isGm: true);
        var player = world.Player(caster);
        SetCastSpeed(world, caster, 250);

        StartCast(world, caster, spellId: 24); // Invisibility, 30 MP
        world.Advance(400);
        ReleaseCast(world, caster, player.PosX, player.PosY);

        Assert.Equal(70, player.Mp);
        Assert.Equal(70, Assert.Single(caster.All<HpUpdated>()).Mp);
        Assert.DoesNotContain(caster.Messages, message => message.PayloadCase == ServerMessage.PayloadOneofCase.SpellCastFailed);
    }

    [Fact]
    public void CastStart_WithoutEnoughMp_IsRefusedBeforeTheCastBarAndCostsNothing() {
        using var world = new TestWorld();
        var caster = world.JoinPlayer("caster", persistedState: State(mp: 5));
        var observer = world.JoinPlayer("observer");
        var player = world.Player(caster);
        Assert.Equal(5, player.Mp);

        StartCast(world, caster, spellId: 0); // Energy Bolt costs 8

        Assert.Equal(5, player.Mp);
        Assert.Null(player.RequestedSpellId);
        var failed = caster.Single<SpellCastFailed>();
        Assert.NotNull(failed);
        Assert.Equal(SpellCastFailReason.NotEnoughMp, failed!.Reason);
        Assert.DoesNotContain(observer.Messages, message => message.PayloadCase == ServerMessage.PayloadOneofCase.SpellCastStarted);
    }

    [Fact]
    public void CastStart_WithNoMpAtAll_IsRefused() {
        using var world = new TestWorld();
        var caster = world.JoinPlayer("caster", persistedState: State(mp: 0));
        var player = world.Player(caster);

        StartCast(world, caster, spellId: 0);

        Assert.Equal(0, player.Mp);
        Assert.Equal(SpellCastFailReason.NotEnoughMp, caster.Single<SpellCastFailed>()!.Reason);
    }

    [Fact]
    public void CastRelease_AfterTheManaIsGone_IsRefusedAndKeepsTheRemainingMp() {
        using var world = new TestWorld();
        var caster = world.JoinPlayer("caster", persistedState: State(mp: 8));
        var player = world.Player(caster);
        Assert.Equal(8, player.Mp);

        StartCast(world, caster, spellId: 0); // affordable at start
        world.Advance(1400);
        // Anything that drains MP during the cast bar must make the release fail without a second charge.
        player.ApplyPersistedState(State(mp: 3));
        caster.ClearMessages();
        ReleaseCast(world, caster, player.PosX, player.PosY);

        Assert.Equal(3, player.Mp);
        var failed = caster.Single<SpellCastFailed>();
        Assert.NotNull(failed);
        Assert.Equal(SpellCastFailReason.NotEnoughMp, failed!.Reason);
    }

    [Fact]
    public void CancelledCast_CostsNothing() {
        using var world = new TestWorld();
        var caster = world.JoinPlayer("caster", isGm: true);
        var player = world.Player(caster);

        StartCast(world, caster, spellId: 0);
        world.Send(caster, new ClientMessage { SpellCastCancelRequest = new SpellCastCancelRequest() });

        Assert.Equal(100, player.Mp);
        Assert.Null(player.RequestedSpellId);
    }

    [Fact]
    public void ReleaseWithoutAStartedCast_CostsNothing() {
        using var world = new TestWorld();
        var caster = world.JoinPlayer("caster");
        var player = world.Player(caster);

        ReleaseCast(world, caster, player.PosX, player.PosY);

        Assert.Equal(100, player.Mp);
        Assert.Contains(caster.Messages, message => message.PayloadCase == ServerMessage.PayloadOneofCase.SpellCastFailed);
    }

    [Fact]
    public void ReleaseBeforeTheCastBarFinishes_CostsNothing() {
        using var world = new TestWorld();
        var caster = world.JoinPlayer("caster");
        var player = world.Player(caster);

        StartCast(world, caster, spellId: 0);
        ReleaseCast(world, caster, player.PosX, player.PosY); // immediately: timing violation

        Assert.Equal(100, player.Mp);
        Assert.Contains(caster.Messages, message => message.PayloadCase == ServerMessage.PayloadOneofCase.SpellCastFailed);
    }

    [Fact]
    public void NoClientPacketCanSetHpOrMp() {
        using var world = new TestWorld();
        var session = world.JoinPlayer("normal-player");
        var player = world.Player(session);
        var before = (Hp: player.Hp, Mp: player.Mp, MaxHp: player.MaxHp, MaxMp: player.MaxMp, Level: player.Level);

        foreach (var packet in new[] {
                     StatPacket("damage", 999),
                     StatPacket("range", 19),
                     StatPacket("attackSpeed", 200),
                     StatPacket("castSpeed", 200),
                     StatPacket("stun", 2000),
                     StatPacket("movementSpeed", 100),
                 }) {
            world.Send(session, packet);
        }

        Assert.Equal(before, (player.Hp, player.Mp, player.MaxHp, player.MaxMp, player.Level));
        Assert.Contains(session.Messages, message =>
            message.PayloadCase == ServerMessage.PayloadOneofCase.SendMessage &&
            message.SendMessage.Message.Contains("restricted to GM"));
    }

    // 3) Potions -----------------------------------------------------------------

    [Fact]
    public void RedPotion_RestoresTheConfiguredHpAndSpendsExactlyOne() {
        using var world = new TestWorld();
        var session = world.JoinPlayer("hero", persistedState: State(hp: 500, bag: PotionStack(RedPotionId, quantity: 3)));
        var player = world.Player(session);

        Consume(world, session, PotionUid);

        Assert.Equal(650, player.Hp);
        Assert.Equal(2, BagQuantity(player, PotionUid));
        var update = Assert.Single(session.All<HpUpdated>());
        Assert.Equal(650, update.Hp);
        Assert.Equal(1_000, update.MaxHp);
        var progress = Assert.Single(session.All<PlayerProgress>());
        Assert.Equal(650, progress.Hp);
        Assert.DoesNotContain(session.Messages, message => message.PayloadCase == ServerMessage.PayloadOneofCase.ItemRemovedFromBag);
    }

    [Fact]
    public void LastPotionInTheStack_IsRemovedFromTheBag() {
        using var world = new TestWorld();
        var session = world.JoinPlayer("hero", persistedState: State(hp: 700, bag: PotionStack(RedPotionId, quantity: 1)));
        var player = world.Player(session);

        Consume(world, session, PotionUid);

        Assert.Equal(850, player.Hp);
        Assert.DoesNotContain(player.InventoryManager.BagItems, item => item.ItemUid == PotionUid);
        var removed = Assert.Single(session.All<ItemRemovedFromBag>());
        Assert.Equal(PotionUid, removed.ItemUid);
    }

    [Fact]
    public void Potion_HealingIsClampedAtMaxHpAndStillSpendsTheItem() {
        using var world = new TestWorld();
        var session = world.JoinPlayer("hero", persistedState: State(hp: 950, bag: PotionStack(BigRedPotionId, quantity: 2)));
        var player = world.Player(session);

        Consume(world, session, PotionUid);

        Assert.Equal(1_000, player.Hp);
        Assert.Equal(1, BagQuantity(player, PotionUid));
    }

    [Fact]
    public void HpPotion_AtFullHp_IsNotSpent() {
        using var world = new TestWorld();
        var session = world.JoinPlayer("hero", persistedState: State(bag: PotionStack(RedPotionId, quantity: 2)));
        var player = world.Player(session);
        Assert.Equal(player.MaxHp, player.Hp);

        Consume(world, session, PotionUid);

        Assert.Equal(2, BagQuantity(player, PotionUid));
        Assert.DoesNotContain(session.Messages, message => message.PayloadCase == ServerMessage.PayloadOneofCase.HpUpdated);
    }

    [Fact]
    public void BluePotion_RestoresMpAndClampsAtMaxMp() {
        using var world = new TestWorld();
        var session = world.JoinPlayer("hero", persistedState: State(mp: 20, bag: PotionStack(BluePotionId, quantity: 2)));
        var player = world.Player(session);

        Consume(world, session, PotionUid);

        Assert.Equal(60, player.Mp);
        Assert.Equal(1, BagQuantity(player, PotionUid));
        Assert.Equal(60, Assert.Single(session.All<HpUpdated>()).Mp);
    }

    [Fact]
    public void MpPotion_AtFullMp_IsNotSpent() {
        using var world = new TestWorld();
        var session = world.JoinPlayer("hero", persistedState: State(bag: PotionStack(BluePotionId, quantity: 2)));
        var player = world.Player(session);

        Consume(world, session, PotionUid);

        Assert.Equal(2, BagQuantity(player, PotionUid));
        Assert.Equal(player.MaxMp, player.Mp);
        Assert.DoesNotContain(session.Messages, message => message.PayloadCase == ServerMessage.PayloadOneofCase.HpUpdated);
    }

    [Fact]
    public void Potion_OnADeadCharacter_IsNotSpentAndDoesNotRevive() {
        using var world = new TestWorld();
        var session = world.JoinPlayer("hero", persistedState: State(bag: PotionStack(RedPotionId, quantity: 2)));
        var player = world.Player(session);
        player.ApplyDamage(player.MaxHp);
        Assert.True(player.IsDead);

        Consume(world, session, PotionUid);

        Assert.True(player.IsDead);
        Assert.Equal(0, player.Hp);
        Assert.Equal(2, BagQuantity(player, PotionUid));
    }

    [Fact]
    public void Potion_WithoutARestoreConfigured_IsNotSpent() {
        using var world = new TestWorld();
        var session = world.JoinPlayer("hero", persistedState: State(hp: 400, bag: PotionStack(GreenPotionId, quantity: 3)));
        var player = world.Player(session);

        Consume(world, session, PotionUid);

        Assert.Equal(3, BagQuantity(player, PotionUid));
        Assert.Equal(400, player.Hp);
        Assert.DoesNotContain(session.Messages, message => message.PayloadCase == ServerMessage.PayloadOneofCase.HpUpdated);
    }

    [Fact]
    public void ConsumeRequest_ForAnItemThePlayerDoesNotOwn_ChangesNothing() {
        using var world = new TestWorld();
        var session = world.JoinPlayer("hero", persistedState: State(hp: 400, bag: PotionStack(RedPotionId, quantity: 1)));
        var player = world.Player(session);

        Consume(world, session, itemUid: 4_242_424);

        Assert.Equal(400, player.Hp);
        Assert.Equal(1, BagQuantity(player, PotionUid));
    }

    [Fact]
    public void ConsumeRequest_ForANonConsumable_ChangesNothing() {
        using var world = new TestWorld();
        var bag = new[] {
            new PersistedInventoryItem(ItemId: 2, ItemUid: PotionUid, BagX: null, BagY: null, Quantity: 1, BagZIndex: 0, EffectOverrides: null),
        };
        var session = world.JoinPlayer("hero", persistedState: State(bag: bag));
        var player = world.Player(session);

        Consume(world, session, PotionUid);

        Assert.Single(player.InventoryManager.BagItems);
        Assert.DoesNotContain(session.Messages, message => message.PayloadCase == ServerMessage.PayloadOneofCase.ItemRemovedFromBag);
    }

    [Fact]
    public async Task PotionAndManaState_SurviveSaveAndReload() {
        using var world = new TestWorld();
        var session = world.JoinPlayer("hero", persistedState: State(hp: 500, mp: 20, bag: PotionStack(RedPotionId, quantity: 3)));
        var player = world.Player(session);

        Consume(world, session, PotionUid);
        Assert.Equal(650, player.Hp);
        Assert.Equal(2, BagQuantity(player, PotionUid));

        var completion = world.RequestSave(session);
        var state = Assert.IsType<PlayerPersistenceState>(await completion.Task);

        Assert.Equal(650, state.Hp);
        Assert.Equal(20, state.Mp);
        var saved = Assert.Single(state.BagItems!, item => item.ItemUid == PotionUid);
        Assert.Equal(2, saved.Quantity);

        using var reload = new TestWorld();
        var reloadedSession = reload.JoinPlayer("hero", persistedState: state);
        var reloaded = reload.Player(reloadedSession);
        Assert.Equal(650, reloaded.Hp);
        Assert.Equal(20, reloaded.Mp);
        Assert.Equal(2, BagQuantity(reloaded, PotionUid));

        Consume(reload, reloadedSession, PotionUid);
        Assert.Equal(800, reloaded.Hp);
        Assert.Equal(1, BagQuantity(reloaded, PotionUid));
    }

    // 4) Combat stats: attack up, damage down, never below one --------------------

    [Fact]
    public void MonsterDamage_IsReducedByTheLevelsDefenseAndTheWireNumberMatchesTheHpLost() {
        using var world = new TestWorld();
        var veteranSession = world.JoinPlayer("veteran", isGm: true, persistedState: State(level: 10));
        var veteran = world.Player(veteranSession);
        veteran.SetSpawnProtection(false);
        SummonAttacker(world, veteranSession, attackDamage: 100);
        Assert.True(world.AdvanceUntil(() => veteran.Hp < veteran.MaxHp), "a hostile summoned monster must hit the adjacent player");
        Assert.Equal(4, veteran.DamageReductionPercent);
        Assert.Equal(veteran.MaxHp - 96, veteran.Hp);
        Assert.Contains(FrameDamages(veteranSession), damage => damage == 96);
    }

    [Fact]
    public void MonsterDamage_OnALevelOneCharacter_IsUnreduced() {
        using var world = new TestWorld();
        // A GM session is used only because summoning is an admin packet; GM carries no combat bonus.
        var rookieSession = world.JoinPlayer("rookie", isGm: true);
        var rookie = world.Player(rookieSession);
        rookie.SetSpawnProtection(false);
        SummonAttacker(world, rookieSession, attackDamage: 100);
        Assert.True(world.AdvanceUntil(() => rookie.Hp < rookie.MaxHp));
        Assert.Equal(0, rookie.DamageReductionPercent);
        Assert.Equal(rookie.MaxHp - 100, rookie.Hp);
        Assert.Contains(FrameDamages(rookieSession), damage => damage == 100);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(-25, 0)]
    [InlineData(1, 1)]
    [InlineData(50, 40)]
    public void IncomingDamage_IsNeverNegativeAndNeverZeroOnceItHasLanded(int raw, int expected) {
        // Level 50 carries 20% reduction, so a 50 hit lands as 40; a 1 hit still lands as the minimum 1, and nothing
        // negative or zero-damage ever reaches HP.
        Assert.Equal(expected, LevelRules.ApplyIncomingDamageReduction(raw, level: 50));
        Assert.Equal(1, LevelRules.ApplyIncomingDamageReduction(1, level: LevelRules.MaxLevel));
    }

    [Fact]
    public void PlayerAttack_ScalesWithLevelAgainstMonsters() {
        using var world = new TestWorld();
        var veteranSession = world.JoinPlayer("veteran", isGm: true, persistedState: State(level: 10));
        var veteran = world.Player(veteranSession);
        SummonDummy(world, veteranSession);
        var dummy = Assert.Single(world.Arena.EnumerateMonsters());
        Assert.True(world.AdvanceUntil(() => veteran.IsMonsterInRange(dummy.MonsterId)));

        AttackMonster(world, veteranSession, dummy.MonsterId);

        Assert.True(world.AdvanceUntil(() => dummy.Hp < dummy.MaxHp));
        Assert.Equal(127, dummy.MaxHp - dummy.Hp);
        Assert.Contains(TakenDamages(veteranSession), damage => damage == 127);
    }

    // 5) Kill reward attribution ------------------------------------------------

    [Fact]
    public void KillReward_GoesToTheKillingBlowOnly_NotToEveryAttacker() {
        (int cx, int cy) = (0, 0);
        using (var probe = new TestWorld()) {
            (cx, cy) = probe.CenterSpawnCell;
        }

        using var world = new TestWorld(dwellAreas: new[] {
            new GameWorldDwellAreaConfig(MonsterId: 48, Count: 1, Area: new GameWorldDwellAreaBoundsConfig(cx - 2, cy - 2, cx + 2, cy + 2)),
        });
        var heavySession = world.JoinPlayer("heavy", isGm: true);
        var finisherSession = world.JoinPlayer("finisher");
        var heavy = world.Player(heavySession);
        var finisher = world.Player(finisherSession);
        SetAttackDamage(world, heavySession, 550);

        var target = Assert.Single(world.Arena.EnumerateMonsters());
        Assert.Equal(1_200, target.MaxHp);
        Assert.True(world.AdvanceUntil(() => heavy.IsMonsterInRange(target.MonsterId) && finisher.IsMonsterInRange(target.MonsterId)),
            "both characters must see the monster to attack it");

        // 1200 -> 650 (heavy) -> 100 (heavy) -> 0 (finisher's 100).
        AttackUntilHp(world, heavySession, target, expectedHp: 650);
        AttackUntilHp(world, heavySession, target, expectedHp: 100);
        AttackUntilHp(world, finisherSession, target, expectedHp: 0);

        Assert.True(target.Dead);
        var paid = Assert.Single(finisherSession.All<ExpGained>());
        Assert.Equal(844, paid.Amount);
        Assert.Empty(heavySession.All<ExpGained>());
        // 844 experience is two level-ups (100, then 303), so the finisher stands at level 3 with 441 toward level 4.
        Assert.Equal(3, finisher.Level);
        Assert.Equal(441, finisher.Experience);
        Assert.Equal(0, heavy.Experience);
        Assert.Equal(1, heavy.Level);
    }

    // Helpers --------------------------------------------------------------------

    private static void SetCastSpeed(TestWorld world, TestSession session, int castSpeedMs) =>
        world.Send(session, new ClientMessage {
            ChangePlayerCastSpeedRequest = new ChangePlayerCastSpeedRequest { CastSpeedMs = castSpeedMs },
        });

    private static void SetAttackDamage(TestWorld world, TestSession session, int damage) =>
        world.Send(session, new ClientMessage {
            ChangePlayerAttackDamageRequest = new ChangePlayerAttackDamageRequest { AttackDamage = damage },
        });

    private static void StartCast(TestWorld world, TestSession session, int spellId) =>
        world.Send(session, new ClientMessage { SpellCastStartRequest = new SpellCastStartRequest { SpellId = spellId } });

    private static void ReleaseCast(TestWorld world, TestSession session, int x, int y) =>
        world.Send(session, new ClientMessage { SpellCastRequest = new SpellCastRequest { X = x, Y = y } });

    private static void Consume(TestWorld world, TestSession session, long itemUid) =>
        world.Send(session, new ClientMessage { ConsumeItemRequest = new ConsumeItemRequest { ItemUid = itemUid } });

    private static void AttackMonster(TestWorld world, TestSession session, long monsterId) =>
        world.Send(session, new ClientMessage {
            PlayerAttackedMonsterRequest = new PlayerAttackedMonsterRequest {
                MonsterId = monsterId,
                RangedAttack = false,
                AttackType = (int)AttackType.NoInterrupt,
            },
        });

    /// <summary>Attacks until the monster's HP reaches <paramref name="expectedHp"/> (or the budget runs out), re-sending the attack because a wandering target can be out of reach for one attempt.</summary>
    private static void AttackUntilHp(TestWorld world, TestSession session, GameWorldMonster monster, int expectedHp) {
        for (var attempt = 0; attempt < 24 && monster.Hp > expectedHp; attempt++) {
            if (monster.Hp <= 0) {
                return;
            }

            AttackMonster(world, session, monster.MonsterId);
            world.Advance(220);
        }

        Assert.Equal(expectedHp, monster.Hp);
    }

    /// <summary>Summons a hostile, immobile monster next to the GM so it attacks that player.</summary>
    private static void SummonAttacker(TestWorld world, TestSession summoner, int attackDamage) {
        world.Send(summoner, new ClientMessage {
            SummonMonsterRequested = new SummonMonsterRequested {
                Sprite = world.Data.FirstMonsterSprite,
                MovementSpeedMs = 2_000, // 2000 means "does not move"
                Direction = 4,
                AttackType = (int)AttackType.NoInterrupt,
                StunDurationMs = 200,
                MaxHp = 1_000,
                AttackDamage = attackDamage,
                AttackSpeedMs = 200,
                Allegiance = (int)MonsterAllegiance.Hostile,
                SummonCount = 1,
            },
        });
    }

    /// <summary>Summons a neutral, immobile monster next to the GM so it can be hit without fighting back.</summary>
    private static void SummonDummy(TestWorld world, TestSession summoner) {
        world.Send(summoner, new ClientMessage {
            SummonMonsterRequested = new SummonMonsterRequested {
                Sprite = world.Data.FirstMonsterSprite,
                MovementSpeedMs = 2_000,
                Direction = 4,
                AttackType = (int)AttackType.NoInterrupt,
                StunDurationMs = 200,
                MaxHp = 1_000,
                AttackDamage = 1,
                AttackSpeedMs = 2_000,
                Allegiance = (int)MonsterAllegiance.Neutral,
                SummonCount = 1,
            },
        });
    }

    /// <summary>Damage numbers the server put on the wire for hits this player took.</summary>
    private static int[] FrameDamages(TestSession session) =>
        session.Messages
            .Where(message => message.PayloadCase is
                ServerMessage.PayloadOneofCase.PlayerReceiveDamage or
                ServerMessage.PayloadOneofCase.PlayerTakeDamage)
            .Select(message => message.PayloadCase == ServerMessage.PayloadOneofCase.PlayerReceiveDamage
                ? message.PlayerReceiveDamage.Damage
                : message.PlayerTakeDamage.Damage)
            .ToArray();

    /// <summary>Damage numbers the server put on the wire for hits this player landed on a monster.</summary>
    private static int[] TakenDamages(TestSession session) =>
        session.All<MonsterTakeDamage>().Select(message => message.Damage).ToArray();

    private static PersistedInventoryItem[] PotionStack(int itemId, int quantity) => new[] {
        new PersistedInventoryItem(ItemId: itemId, ItemUid: PotionUid, BagX: null, BagY: null, Quantity: quantity, BagZIndex: 0, EffectOverrides: null),
    };

    private static int BagQuantity(GameWorldPlayer player, long itemUid) =>
        player.InventoryManager.BagItems.Single(item => item.ItemUid == itemUid).Quantity;

    private static PlayerPersistenceState State(
        int? level = 1,
        int? hp = null,
        int? mp = null,
        int castSpeed = 1_200,
        PersistedInventoryItem[]? bag = null,
        string characterName = "Aragorn") =>
        new(
            GameWorldId: "aresden",
            X: 0,
            Y: 0,
            MovementSpeedMs: 220,
            CastSpeedMs: castSpeed,
            AttackSpeedMs: 600,
            AttackRange: 3,
            Damage: 100,
            StunDuration: 500,
            AttackType: (int)AttackType.Stun,
            AttackMode: true,
            RunMode: true,
            AllowDashAttack: true,
            BagItems: bag,
            CharacterName: characterName,
            Level: level,
            Exp: 0,
            Hp: hp,
            Mp: mp,
            DamageOverride: 0);

    private static ClientMessage StatPacket(string kind, int value) => kind switch {
        "damage" => new ClientMessage { ChangePlayerAttackDamageRequest = new ChangePlayerAttackDamageRequest { AttackDamage = value } },
        "range" => new ClientMessage { ChangePlayerAttackRangeRequest = new ChangePlayerAttackRangeRequest { AttackRangeCells = value } },
        "attackSpeed" => new ClientMessage { ChangePlayerAttackSpeedRequest = new ChangePlayerAttackSpeedRequest { AttackSpeedMs = value } },
        "castSpeed" => new ClientMessage { ChangePlayerCastSpeedRequest = new ChangePlayerCastSpeedRequest { CastSpeedMs = value } },
        "stun" => new ClientMessage { ChangePlayerAttackStunDurationRequest = new ChangePlayerAttackStunDurationRequest { AttackStunDurationMs = value } },
        "movementSpeed" => new ClientMessage { ChangePlayerMovementSpeedRequest = new ChangePlayerMovementSpeedRequest { MovementSpeedMs = value } },
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };
}
