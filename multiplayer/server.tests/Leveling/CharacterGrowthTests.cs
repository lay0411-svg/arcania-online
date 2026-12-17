using Mmorpg.Network;
using Server.Characters;
using Server.Leveling;
using Server.Tests.Infrastructure;
using Server.World.Game;
using Xunit;

namespace Server.Tests.Leveling;

/// <summary>
/// Phase 2-1 character growth: the designed level-1 baseline, the experience curve and level-up growth, the max-level
/// ceiling, clamped/refused abnormal values, kill experience paid exactly once from the death hook, damage reduction,
/// persistence across save/reload, and cross-account isolation of the new fields.
/// </summary>
public sealed class CharacterGrowthTests {
    // 1) Level-1 baseline ---------------------------------------------------------

    [Fact]
    public void NewCharacter_StartsAtLevelOneWithTheDesignedBaseline() {
        using var world = new TestWorld();
        var session = world.JoinPlayer("Hyeon");
        var player = world.Player(session);

        Assert.Equal(1, player.Level);
        Assert.Equal(0, player.Experience);
        Assert.Equal(LevelRules.ExpToNext(1), player.ExperienceToNextLevel);
        Assert.Equal(1_000, player.MaxHp);
        Assert.Equal(1_000, player.Hp);
        Assert.Equal(100, player.MaxMp);
        Assert.Equal(100, player.Mp);
        Assert.Equal(100, player.Damage);
        Assert.Equal(0, player.Defense);
        Assert.Equal(0, player.DamageReductionPercent);
        Assert.False(player.IsMaxLevel);
    }

    [Fact]
    public void InitialState_CarriesLevelExperienceAndManaForTheHud() {
        using var world = new TestWorld();
        var session = world.JoinPlayer("Hyeon");

        var initial = Assert.IsType<InitialState>(session.Single<InitialState>());
        Assert.Equal(1, initial.Level);
        Assert.Equal(0, initial.Exp);
        Assert.Equal(100, initial.ExpNext);
        Assert.Equal(1_000, initial.Hp);
        Assert.Equal(1_000, initial.MaxHp);
        Assert.Equal(100, initial.Mp);
        Assert.Equal(100, initial.MaxMp);
        Assert.Equal(0, initial.Defense);
        Assert.Equal(0, initial.DamageReductionPercent);
    }

    // 2) Experience and level-up -------------------------------------------------

    [Fact]
    public void Experience_ReachingTheRequirement_LevelsUpWithGrowthAndBonusHeal() {
        using var world = new TestWorld();
        var player = world.Player(world.JoinPlayer("Hyeon"));
        player.ApplyDamage(400);
        Assert.Equal(600, player.Hp);

        var reached = player.AddExperience(LevelRules.ExpToNext(1));

        Assert.Equal(new[] { 2 }, reached);
        Assert.Equal(2, player.Level);
        Assert.Equal(0, player.Experience);
        Assert.Equal(1_020, player.MaxHp);
        Assert.Equal(110, player.MaxMp);
        Assert.Equal(103, player.Damage);
        // +20 max HP carried into current HP, plus the 10% bonus heal (102) of the new max.
        Assert.Equal(600 + 20 + 102, player.Hp);
        Assert.Equal(LevelRules.ExpToNext(2), player.ExperienceToNextLevel);
    }

    [Fact]
    public void Experience_BelowTheRequirement_OnlyAccumulates() {
        using var world = new TestWorld();
        var player = world.Player(world.JoinPlayer("Hyeon"));

        var reached = player.AddExperience(40);

        Assert.Empty(reached);
        Assert.Equal(1, player.Level);
        Assert.Equal(40, player.Experience);
    }

    [Fact]
    public void Experience_CrossingSeveralLevelsAtOnce_AppliesEveryLevelUp() {
        using var world = new TestWorld();
        var player = world.Player(world.JoinPlayer("Hyeon"));

        var reached = player.AddExperience(LevelRules.Table.CumulativeTo(5));

        Assert.Equal(new[] { 2, 3, 4, 5 }, reached);
        Assert.Equal(5, player.Level);
        Assert.Equal(0, player.Experience);
        Assert.Equal(1_080, player.MaxHp);
        Assert.Equal(140, player.MaxMp);
        Assert.Equal(112, player.Damage);
        Assert.Equal(1, player.Defense);
        Assert.Equal(2, player.DamageReductionPercent);
        Assert.Equal(player.MaxHp, player.Hp);
    }

    [Fact]
    public void MaxLevel_StopsLevellingAndCapsExperience() {
        using var world = new TestWorld();
        var player = world.Player(world.JoinPlayer("Hyeon"));

        player.AddExperience(1_500_000);

        Assert.Equal(LevelRules.MaxLevel, player.Level);
        Assert.Equal(50, player.Level);
        Assert.True(player.IsMaxLevel);
        Assert.Equal(LevelRules.MaxExperienceAt(50), player.Experience);
        Assert.Equal(0, player.ExperienceToNextLevel);
        // Designed level-50 caps.
        Assert.Equal(1_980, player.MaxHp);
        Assert.Equal(590, player.MaxMp);
        Assert.Equal(247, player.Damage);
        Assert.Equal(10, player.Defense);
        Assert.Equal(20, player.DamageReductionPercent);

        Assert.Empty(player.AddExperience(10_000));
        Assert.Equal(50, player.Level);
        Assert.Equal(LevelRules.MaxExperienceAt(50), player.Experience);
    }

    // 3) Server authority over stored/abnormal values ----------------------------

    [Fact]
    public void AbnormalStoredGrowthValues_AreClampedToWhatTheLevelAllows() {
        using var world = new TestWorld();
        var player = world.Player(world.JoinPlayer("Hyeon"));

        player.ApplyPersistedState(State(
            level: 9_999,
            exp: -500,
            hp: 9_999_999,
            mp: -1,
            damageOverride: 99_999));

        Assert.Equal(LevelRules.MaxLevel, player.Level);
        Assert.Equal(0, player.Experience);
        Assert.Equal(LevelRules.MaxHp(player.Level), player.Hp);
        Assert.Equal(0, player.Mp);
        Assert.Equal(1_000, player.Damage);
    }

    [Fact]
    public void NegativeExperience_AwardsNothingAndChangesNothing() {
        using var world = new TestWorld();
        var player = world.Player(world.JoinPlayer("Hyeon"));

        Assert.Empty(player.AddExperience(-1_000));
        Assert.Equal(1, player.Level);
        Assert.Equal(0, player.Experience);
    }

    [Fact]
    public void ClientStatPackets_CannotChangeLevelOrExperience() {
        using var world = new TestWorld();
        var session = world.JoinPlayer("normal-player");
        var player = world.Player(session);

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

        // No client packet carries level or experience; the server-decided growth state is untouched by stat requests.
        Assert.Equal(1, player.Level);
        Assert.Equal(0, player.Experience);
        Assert.Equal(100, player.Damage);
    }

    // 4) Kill experience ---------------------------------------------------------

    [Fact]
    public void KillingAMonster_PaysItsCatalogExperienceExactlyOnce() {
        var slime = ServerTestData.Instance.MonstersById[1];
        Assert.Equal(10, slime.Exp);
        (int cx, int cy) = (0, 0);
        using (var probe = new TestWorld()) {
            (cx, cy) = probe.CenterSpawnCell;
        }

        using var world = new TestWorld(dwellAreas: new[] {
            new GameWorldDwellAreaConfig(MonsterId: 1, Count: 1, Area: new GameWorldDwellAreaBoundsConfig(cx - 2, cy - 2, cx + 2, cy + 2)),
        });
        var session = world.JoinPlayer("hunter");
        var player = world.Player(session);

        var target = Assert.Single(
            world.Arena.EnumerateMonsters().Where(monster => !monster.Dead),
            monster => monster.CatalogMonsterId == 1);
        Assert.Equal(60, target.MaxHp);
        Assert.Equal(10, target.ExperienceReward);

        world.AdvanceUntil(() => player.IsMonsterInRange(target.MonsterId));
        Assert.True(
            Math.Max(Math.Abs(player.PosX - target.PosX), Math.Abs(player.PosY - target.PosY)) <= player.AttackRange,
            $"the spawned slime must be within melee reach of the joining player (player {player.PosX},{player.PosY} monster {target.PosX},{target.PosY})");
        world.Send(session, new ClientMessage {
            PlayerAttackedMonsterRequest = new PlayerAttackedMonsterRequest {
                MonsterId = target.MonsterId,
                RangedAttack = false,
                AttackType = (int)AttackType.NoInterrupt,
            },
        });

        Assert.True(world.AdvanceUntil(() => target.Dead), "a level-1 attack (100) must kill a 60 HP slime");
        var gained = Assert.Single(session.All<ExpGained>());
        Assert.Equal(10, gained.Amount);
        Assert.Equal(10, gained.Exp);
        Assert.Equal(10, player.Experience);
        Assert.Equal(1, player.Level);

        var progress = Assert.Single(session.All<PlayerProgress>());
        Assert.Equal(1, progress.Level);
        Assert.Equal(10, progress.Exp);
        Assert.Equal(1_000, progress.Hp);
        Assert.Equal(1_000, progress.MaxHp);

        // Further ticks (corpse decay, respawn) must not pay the same kill again.
        world.Advance(1_200);
        Assert.Single(session.All<ExpGained>());
        Assert.Equal(10, player.Experience);
    }

    [Fact]
    public void GmSummonedMonster_PaysNoExperience() {
        using var world = new TestWorld();
        var gm = world.JoinPlayer("gm-player", isGm: true);
        var fighter = world.JoinPlayer("fighter");

        world.Send(gm, new ClientMessage {
            SummonMonsterRequested = new SummonMonsterRequested {
                Sprite = world.Data.FirstMonsterSprite,
                MovementSpeedMs = 800,
                Direction = 4,
                AttackType = 0,
                StunDurationMs = 200,
                MaxHp = 100,
                AttackDamage = 1,
                AttackSpeedMs = 2000,
                Allegiance = (int)MonsterAllegiance.Neutral,
                SummonCount = 1,
            },
        });

        var monster = Assert.Single(world.Arena.EnumerateMonsters());
        Assert.Equal(0, monster.ExperienceReward);
        world.AdvanceUntil(() => fighter.Messages.Any(message => message.PayloadCase == ServerMessage.PayloadOneofCase.MonstersEnteredRange));
        world.Send(fighter, new ClientMessage {
            PlayerAttackedMonsterRequest = new PlayerAttackedMonsterRequest {
                MonsterId = monster.MonsterId,
                RangedAttack = false,
                AttackType = (int)AttackType.Stun,
            },
        });

        Assert.True(world.AdvanceUntil(() => monster.Dead));
        Assert.Empty(fighter.All<ExpGained>());
        Assert.Equal(0, world.Player(fighter).Experience);
    }

    // 5) Damage reduction --------------------------------------------------------

    [Theory]
    [InlineData(1, 100, 100)]
    [InlineData(5, 100, 98)]
    [InlineData(10, 100, 96)]
    [InlineData(50, 100, 80)]
    [InlineData(50, 1, 1)]
    [InlineData(50, 0, 0)]
    public void IncomingDamage_IsReducedByTheLevelsDefense(int level, int raw, int expected) {
        Assert.Equal(expected, LevelRules.ApplyIncomingDamageReduction(raw, level));
    }

    [Fact]
    public void IncomingDamageReduction_IsCappedAtSixtyPercent() {
        // Level 50 carries 10 defense points (20%); the hard cap stays in place for whatever later systems add.
        Assert.Equal(20, LevelRules.DamageReductionPercent(50));
        Assert.Equal(LevelRules.MaxDamageReductionPercent, LevelRules.DamageReductionPercent(LevelRules.MaxLevel) * 3);
        Assert.True(LevelRules.DamageReductionPercent(int.MaxValue) <= LevelRules.MaxDamageReductionPercent);
    }

    // 6) Persistence -------------------------------------------------------------

    [Fact]
    public async Task Growth_SurvivesSaveAndReload() {
        using var world = new TestWorld();
        var session = world.JoinPlayer("Hyeon");
        var player = world.Player(session);
        player.AddExperience(LevelRules.Table.CumulativeTo(6) + 500);
        player.ApplyDamage(300);
        var expected = (Level: player.Level, Exp: player.Experience, Hp: player.Hp, Mp: player.Mp);

        var completion = world.RequestSave(session);
        var state = Assert.IsType<PlayerPersistenceState>(await completion.Task);

        Assert.Equal(6, state.Level);
        Assert.Equal(expected.Exp, state.Exp);
        Assert.Equal(expected.Hp, state.Hp);
        Assert.Equal(expected.Mp, state.Mp);
        Assert.Equal(0, state.DamageOverride);

        using var reload = new TestWorld();
        var reloadedSession = reload.JoinPlayer("Hyeon", persistedState: state);
        var reloaded = reload.Player(reloadedSession);

        Assert.Equal(6, reloaded.Level);
        Assert.Equal(expected.Exp, reloaded.Experience);
        Assert.Equal(expected.Hp, reloaded.Hp);
        Assert.Equal(expected.Mp, reloaded.Mp);
        Assert.Equal(LevelRules.MaxHp(6), reloaded.MaxHp);
        Assert.Equal(LevelRules.Attack(6), reloaded.Damage);
    }

    [Fact]
    public void LegacySave_WithoutGrowthFields_BecomesALevelOneCharacter() {
        using var world = new TestWorld();

        var legacy = world.JoinPlayer("legacy", persistedState: State(level: null, exp: null, hp: null, mp: null, damageOverride: null, damage: 100));
        var legacyPlayer = world.Player(legacy);
        Assert.Equal(1, legacyPlayer.Level);
        Assert.Equal(0, legacyPlayer.Experience);
        Assert.Equal(1_000, legacyPlayer.Hp);
        Assert.Equal(100, legacyPlayer.Mp);
        Assert.Equal(100, legacyPlayer.Damage);

        // A non-100 Damage in a legacy save can only be a GM slider value, so it survives as an override.
        var gmEdited = world.JoinPlayer("gm-edited", persistedState: State(level: null, exp: null, hp: null, mp: null, damageOverride: null, damage: 250));
        Assert.Equal(250, world.Player(gmEdited).Damage);

        // Once a save carries a level, its attack follows the level again (an override of 0 means "derive").
        var levelled = world.JoinPlayer("levelled", persistedState: State(level: 10, exp: 0, hp: null, mp: null, damageOverride: 0, damage: 100));
        Assert.Equal(10, world.Player(levelled).Level);
        Assert.Equal(127, world.Player(levelled).Damage);
    }

    [Fact]
    public async Task AnotherAccount_CannotReadOrWriteGrowthState() {
        using var store = await new TempCharacterStore().InitializeAsync();
        var owner = await store.AddAccountAsync("Owner");
        var stranger = await store.AddAccountAsync("Stranger");
        var service = new CharacterService(store.Characters, new ManualTimeProvider(AuthTestDefaults.StartUtc));
        var created = await service.CreateAsync(owner.AccountId, "Aragorn");
        Assert.True(created.Succeeded, created.Message);
        var characterId = created.Character!.CharacterId;

        var state = State(level: 30, exp: 1, hp: 1_400, mp: 350, damageOverride: 0);
        var saved = await service.SaveAsync(owner.AccountId, characterId, state);
        Assert.True(saved.Succeeded, saved.Message);

        Assert.Null(await service.LoadAsync(stranger.AccountId, characterId));
        var refused = await service.SaveAsync(stranger.AccountId, characterId, state with { Level = 50 });
        Assert.False(refused.Succeeded);

        var loaded = await service.LoadAsync(owner.AccountId, characterId);
        Assert.NotNull(loaded);
        Assert.Equal(30, loaded.State.Level);
    }

    [Fact]
    public async Task SaveAck_StillSucceedsForAStateWithGrowthFields() {
        using var store = await new TempCharacterStore().InitializeAsync();
        var account = await store.AddAccountAsync("Hero");
        var clock = new ManualTimeProvider(AuthTestDefaults.StartUtc);
        var service = new CharacterService(store.Characters, clock);
        var created = await service.CreateAsync(account.AccountId, "Aragorn");
        Assert.True(created.Succeeded, created.Message);
        var coordinator = new CharacterSaveCoordinator(service, clock);
        var state = State(level: 12, exp: 777, hp: 1_100, mp: 200, damageOverride: 0);

        var ack = await coordinator.HandleAsync(
            account.AccountId,
            created.Character!.CharacterId,
            new SaveCharacterRequest { RequestId = "growth-save", ClientSequence = 1, ExpectedVersion = 0 },
            _ => Task.FromResult<PlayerPersistenceState?>(state));

        Assert.True(ack.Success);
        Assert.Equal(SaveCharacterResult.Ok, ack.Result);
        var loaded = await service.LoadAsync(account.AccountId, created.Character.CharacterId);
        Assert.NotNull(loaded);
        Assert.Equal(12, loaded.State.Level);
        Assert.Equal(777, loaded.State.Exp);
        Assert.Equal(1_100, loaded.State.Hp);
        Assert.Equal(200, loaded.State.Mp);
    }

    // 7) Config integrity --------------------------------------------------------

    [Fact]
    public void PackagedLevelTable_MatchesTheDesignFormula() {
        var packaged = LevelTable.FromConfig(TestRepository.LoadConfig<LevelTableConfig>("Levels.json"));
        var formula = LevelTable.FromFormula(LevelRules.DefaultMaxLevel);

        Assert.Equal(50, packaged.MaxLevel);
        Assert.Equal(formula.ToArray(), packaged.ToArray());
        Assert.Equal(100, packaged.ExpToNext(1));
        Assert.Equal(50_619, packaged.ExpToNext(49));
        Assert.Equal(0, packaged.ExpToNext(50));
        Assert.Equal(979_397, packaged.CumulativeTo(50));
        Assert.Equal(LevelRules.MaxLevel, packaged.MaxLevel);
        Assert.Equal(packaged.ToArray(), LevelRules.Table.ToArray());
    }

    [Fact]
    public void DeployedMonsters_RewardExperienceAndMatchTheDesignedBalance() {
        var monsters = ServerTestData.Instance.MonstersById;

        var expected = new (int Id, int Exp, int Hp, int Damage)[] {
            (1, 10, 60, 6),
            (50, 58, 190, 12),
            (51, 92, 200, 12),
            (40, 176, 340, 22),
            (0, 278, 260, 30),
            (32, 336, 500, 32),
            (14, 398, 650, 44),
            (60, 533, 600, 40),
            (47, 606, 680, 46),
            (48, 844, 1_200, 70),
            (12, 1_020, 1_400, 80),
            (28, 1_207, 1_500, 85),
        };

        foreach (var row in expected) {
            var monster = monsters[row.Id];
            Assert.Equal(row.Exp, monster.Exp);
            Assert.Equal(row.Hp, monster.Hp);
            Assert.Equal(row.Damage, monster.AttackDamageMin);
            Assert.Equal(row.Damage, monster.AttackDamageMax);
        }

        // Every catalog monster declares an experience value; the ones not placed in a field simply reward their tier.
        Assert.All(monsters.Values, monster => Assert.NotNull(monster.Exp));
        Assert.All(monsters.Values, monster => Assert.True(monster.Exp >= 0));
    }

    private static PlayerPersistenceState State(
        int? level = 1,
        int? exp = 0,
        int? hp = null,
        int? mp = null,
        int? damageOverride = 0,
        int damage = 100,
        string characterName = "Aragorn") =>
        new(
            GameWorldId: "aresden",
            X: 0,
            Y: 0,
            MovementSpeedMs: 220,
            CastSpeedMs: 1200,
            AttackSpeedMs: 600,
            AttackRange: 3,
            Damage: damage,
            StunDuration: 500,
            AttackType: (int)AttackType.Stun,
            AttackMode: true,
            RunMode: true,
            AllowDashAttack: true,
            CharacterName: characterName,
            Level: level,
            Exp: exp,
            Hp: hp,
            Mp: mp,
            DamageOverride: damageOverride);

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
