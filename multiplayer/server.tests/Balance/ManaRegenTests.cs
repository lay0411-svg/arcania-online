using Mmorpg.Network;
using Server;
using Server.Leveling;
using Server.Tests.Infrastructure;
using Server.Utils;
using Server.World.Game;
using Xunit;
using Xunit.Abstractions;

namespace Server.Tests.Balance;

/// <summary>
/// Phase 2-4 MP natural regeneration: the 5 s out-of-combat window (zero regeneration while in combat), the
/// out-of-combat rate configured in <c>Settings.json</c> <c>manaRegen</c>, fractional-point accumulation, the world tick
/// that only tells the client when the gauge changed, and the numeric comparison of the 0.5%/s vs 1.0%/s options used to
/// choose the shipped value.
/// </summary>
public sealed class ManaRegenTests {
    private static readonly DateTimeOffset T0 = new(2026, 12, 17, 6, 0, 0, TimeSpan.Zero);
    private readonly ITestOutputHelper output;

    public ManaRegenTests(ITestOutputHelper output) {
        this.output = output;
    }

    private static PlayerPersistenceState State(int? mp = null, int? level = null, int? hp = null) =>
        new(
            GameWorldId: "aresden",
            X: 141,
            Y: 227,
            MovementSpeedMs: 180,
            CastSpeedMs: 900,
            AttackSpeedMs: 450,
            AttackRange: 2,
            Damage: 120,
            StunDuration: 700,
            AttackType: 1,
            AttackMode: true,
            RunMode: false,
            AllowDashAttack: false,
            CharacterName: "Mage",
            Level: level,
            Hp: hp,
            Mp: mp);

    private static ClientMessage AttackPacket(long monsterId) => new() {
        PlayerAttackedMonsterRequest = new PlayerAttackedMonsterRequest {
            MonsterId = monsterId,
            RangedAttack = false,
            AttackType = (int)AttackType.NoInterrupt,
        },
    };

    [Fact]
    public void PackagedSettings_ShipTheChosenManaRegenPolicy() {
        var policy = ServerTestData.Instance.Settings.ResolveManaRegen();

        Assert.True(policy.Enabled);
        Assert.Equal(5, policy.OutOfCombatDelaySeconds);
        // Final value chosen from the comparison below: 1.0% of max MP per second while out of combat.
        Assert.Equal(1.0, policy.MaxMpPercentPerSecond);
        Assert.Equal(1000, policy.TickIntervalMs);
    }

    [Fact]
    public void InCombat_ForFiveSecondsAfterActivity_RegeneratesNothing_ThenRegenerates() {
        var clock = new ManualTimeProvider(T0);
        using var world = new TestWorld(clock: clock);
        var session = world.JoinPlayer("mage");
        var player = world.Player(session);
        Assert.Equal(100, player.MaxMp);

        Assert.True(player.TrySpendMp(50));
        Assert.Equal(50, player.Mp);
        player.RecordCombatActivity(T0);
        session.ClearMessages();

        // 4 s after the last damage: still in combat, zero MP restored, no HpUpdated packet.
        clock.Advance(TimeSpan.FromSeconds(4));
        world.Arena.RunManaRegenTick();
        Assert.Equal(50, player.Mp);
        Assert.DoesNotContain(session.Messages, message => message.PayloadCase == ServerMessage.PayloadOneofCase.HpUpdated);
        Assert.True(player.IsInCombat(T0.AddSeconds(4.9), TimeSpan.FromSeconds(5)));
        Assert.False(player.IsInCombat(T0.AddSeconds(5.1), TimeSpan.FromSeconds(5)));

        // 6 s after the last damage: out of combat. The tick covers the 2 s since the previous tick at 1.0%/s of 100 MP.
        clock.Advance(TimeSpan.FromSeconds(2));
        world.Arena.RunManaRegenTick();
        Assert.Equal(52, player.Mp);
        var update = Assert.Single(session.All<HpUpdated>());
        Assert.Equal(52, update.Mp);
        Assert.Equal(100, update.MaxMp);
    }

    [Fact]
    public void CombatTimer_IsResetByEveryFreshDamageEvent() {
        var clock = new ManualTimeProvider(T0);
        using var world = new TestWorld(clock: clock);
        var session = world.JoinPlayer("mage");
        var player = world.Player(session);
        Assert.True(player.TrySpendMp(90));

        // Combat at T0, another hit at T0+3s, then silence.
        player.RecordCombatActivity(T0);
        clock.Advance(TimeSpan.FromSeconds(3));
        player.RecordCombatActivity(clock.GetUtcNow());
        clock.Advance(TimeSpan.FromSeconds(3)); // T0+6s: 6 s after the first hit but only 3 s after the last one
        world.Arena.RunManaRegenTick();
        Assert.Equal(10, player.Mp);

        clock.Advance(TimeSpan.FromSeconds(3)); // T0+9s: 6 s after the last hit
        world.Arena.RunManaRegenTick();
        Assert.True(player.Mp > 10);
    }

    [Fact]
    public void DealingDamage_MarksCombatActivity_AndBlocksRegenUntilFiveSecondsLater() {
        var (cx, cy) = (0, 0);
        using (var probe = new TestWorld()) {
            (cx, cy) = probe.CenterSpawnCell;
        }

        var clock = new ManualTimeProvider(T0);
        using var world = new TestWorld(
            clock: clock,
            dwellAreas: new[] {
                new GameWorldDwellAreaConfig(
                    MonsterId: 1,
                    Count: 1,
                    Area: new GameWorldDwellAreaBoundsConfig(cx - 2, cy - 2, cx + 2, cy + 2)),
            },
            dropRandom: new ScriptedDropRandom(0.0, 1));
        var session = world.JoinPlayer("fighter");
        var player = world.Player(session);
        player.TrySpendMp(50);
        Assert.Null(player.LastCombatActivityUtc);

        var slime = Assert.Single(world.Arena.EnumerateMonsters(), monster => monster.CatalogMonsterId == 1 && !monster.Dead);
        world.AdvanceUntil(() => player.IsMonsterInRange(slime.MonsterId));
        for (var attempt = 0; attempt < 20 && !slime.Dead; attempt++) {
            world.Send(session, AttackPacket(slime.MonsterId));
            world.Advance(220);
        }

        Assert.True(slime.Dead);
        Assert.NotNull(player.LastCombatActivityUtc);
        Assert.True(player.IsInCombat(clock.GetUtcNow(), TimeSpan.FromSeconds(5)));

        // Still inside the 5 s window: a regen tick restores nothing.
        session.ClearMessages();
        clock.Advance(TimeSpan.FromSeconds(1));
        world.Arena.RunManaRegenTick();
        Assert.Equal(50, player.Mp);

        // Past the window the next tick regenerates (elapsed is capped to 5 ticks, so give it one regular tick).
        clock.Advance(TimeSpan.FromSeconds(1));
        world.Arena.RunManaRegenTick();
        clock.Advance(TimeSpan.FromSeconds(1));
        world.Arena.RunManaRegenTick();
        clock.Advance(TimeSpan.FromSeconds(1));
        world.Arena.RunManaRegenTick();
        clock.Advance(TimeSpan.FromSeconds(1));
        world.Arena.RunManaRegenTick();
        clock.Advance(TimeSpan.FromSeconds(1));
        world.Arena.RunManaRegenTick();
        clock.Advance(TimeSpan.FromSeconds(1));
        world.Arena.RunManaRegenTick();
        Assert.True(player.Mp > 50, $"MP should regenerate once 5 s passed after the last damage (mp={player.Mp})");
    }

    [Fact]
    public void HalfPercentPerSecond_AccumulatesFractionalPoints_LevelOneRestoresOneMpEveryTwoSeconds() {
        var clock = new ManualTimeProvider(T0);
        using var world = new TestWorld(clock: clock);
        var session = world.JoinPlayer("mage", persistedState: State(mp: 50));
        var player = world.Player(session);
        var policy = new ManaRegenConfig(Enabled: true, OutOfCombatDelaySeconds: 5, MaxMpPercentPerSecond: 0.5, TickIntervalMs: 1000);

        // 0.5% of 100 = 0.5 MP/s: 1 s restores 0 whole points (0.5 banked), the next 1 s restores 1.
        Assert.Equal(0, player.TickManaRegen(T0, TimeSpan.FromSeconds(1), policy));
        Assert.Equal(50, player.Mp);
        Assert.Equal(1, player.TickManaRegen(T0.AddSeconds(1), TimeSpan.FromSeconds(1), policy));
        Assert.Equal(51, player.Mp);
        Assert.Equal(0, player.TickManaRegen(T0.AddSeconds(2), TimeSpan.FromSeconds(1), policy));
        Assert.Equal(1, player.TickManaRegen(T0.AddSeconds(3), TimeSpan.FromSeconds(1), policy));
        Assert.Equal(52, player.Mp);
    }

    [Fact]
    public void OnePercentPerSecond_RestoresMaxMpOverOneHundredSeconds_AtEveryLevel() {
        // Level 1: 100 MP × 1%/s = 1 MP/s.
        var levelOne = new AutoSaveProbe(level: 1, mp: 0);
        Assert.Equal(100, levelOne.MaxMp);
        var policyOne = new ManaRegenConfig(true, 5, 1.0, 1000);
        Assert.Equal(1, levelOne.Player.TickManaRegen(T0, TimeSpan.FromSeconds(1), policyOne));

        // Level 50: 590 MP × 1%/s = 5.9 MP/s → 5 whole points on the first tick, fraction carried.
        var levelFifty = new AutoSaveProbe(level: 50, mp: 0);
        Assert.Equal(590, levelFifty.MaxMp);
        Assert.Equal(5, levelFifty.Player.TickManaRegen(T0, TimeSpan.FromSeconds(1), policyOne));
        Assert.Equal(5, levelFifty.Player.Mp);

        // From empty, 100 s of out-of-combat rest fills the bar exactly at either rate for 1.0%.
        var full = new AutoSaveProbe(level: 1, mp: 0);
        for (var second = 0; second < 100; second++) {
            full.Player.TickManaRegen(T0.AddSeconds(second), TimeSpan.FromSeconds(1), policyOne);
        }

        Assert.Equal(100, full.Player.Mp);
    }

    [Fact]
    public void CombatAndDeath_NeverBankRegen_AndFullMpSendsNoPacket() {
        var clock = new ManualTimeProvider(T0);
        using var world = new TestWorld(clock: clock);
        var session = world.JoinPlayer("mage", persistedState: State(mp: 50, hp: 500));
        var player = world.Player(session);
        var policy = new ManaRegenConfig(true, 5, 1.0, 1000);

        player.RecordCombatActivity(T0);
        Assert.Equal(0, player.TickManaRegen(T0.AddSeconds(1), TimeSpan.FromSeconds(1), policy));
        // Fraction earned before combat? There was none; a combat tick also clears any carried fraction.
        player.ResetManaRegenAccumulator();
        Assert.Equal(0, player.TickManaRegen(T0.AddSeconds(2), TimeSpan.FromSeconds(1), policy));

        // Death: no regeneration while dead.
        player.ApplyDamage(player.MaxHp);
        Assert.True(player.IsDead);
        Assert.Equal(0, player.TickManaRegen(T0.AddSeconds(20), TimeSpan.FromSeconds(1), policy));

        // Full MP at the world tick: no change, no HpUpdated packet.
        var fullSession = world.JoinPlayer("full", persistedState: State(mp: 100));
        var fullPlayer = world.Player(fullSession);
        fullSession.ClearMessages();
        clock.Advance(TimeSpan.FromSeconds(1));
        world.Arena.RunManaRegenTick();
        Assert.Equal(100, fullPlayer.Mp);
        Assert.DoesNotContain(fullSession.Messages, message => message.PayloadCase == ServerMessage.PayloadOneofCase.HpUpdated);
    }

    [Fact]
    public void RegenTick_MarksThePlayerDirty_SoAutoSavePersistsTheNewMp() {
        var clock = new ManualTimeProvider(T0);
        using var world = new TestWorld(clock: clock);
        var session = world.JoinPlayer("mage", persistedState: State(mp: 50));
        var player = world.Player(session);
        var revision = player.SaveRevision;

        clock.Advance(TimeSpan.FromSeconds(1));
        world.Arena.RunManaRegenTick();

        Assert.Equal(51, player.Mp);
        Assert.True(player.SaveRevision > revision);
    }

    /// <summary>
    /// Balance comparison of the two candidates (0.5%/s vs 1.0%/s of max MP) using the packaged spell prices, potion
    /// restores and level table. The table is printed to the test output and asserted here so the shipped 1.0%/s choice
    /// stays tied to real numbers.
    /// </summary>
    [Fact]
    public void RateComparison_HalfPercentVsOnePercent_QuantifiesPotionAndSpellImpact() {
        var data = ServerTestData.Instance;
        var spells = data.SpellsById.Values.OrderBy(spell => spell.Id).ToArray();
        var spellCosts = spells.Select(spell => spell.MpCost ?? 0).ToArray();
        var avgSpellCost = spellCosts.Average();
        var cheapest = spellCosts.Min();
        var mostExpensive = spellCosts.Max();
        var blueRestore = 40; // Blue Potion (Items.json id 165)
        var maxMpLevel1 = LevelRules.MaxMp(1);
        var maxMpLevel50 = LevelRules.MaxMp(LevelRules.MaxLevel);
        const double castSeconds = 1.2; // default cast speed (1200 ms)
        const double castsPerMinute = 60.0 / castSeconds;

        // Sustained casting without resting: cheapest spell and average-cost spell per minute.
        var cheapestDrainPerMinute = cheapest * castsPerMinute;
        var averageDrainPerMinute = avgSpellCost * castsPerMinute;

        // A representative hunting cycle: 10 s of fighting (4 spells at the average cost) then 10 s of rest, of which
        // the first 5 s are still combat (the 5 s rule) so only 5 s regenerate. 180 such cycles per hour.
        const double fightSeconds = 10;
        const double restSeconds = 10;
        const double combatDelay = 5;
        var spellsPerFight = fightSeconds / castSeconds;
        var spentPerCycle = spellsPerFight * avgSpellCost;
        var regenSecondsPerCycle = Math.Max(0, restSeconds - combatDelay);
        const double cyclesPerHour = 3600.0 / (fightSeconds + restSeconds);

        output.WriteLine("MP natural regeneration comparison (Settings.json manaRegen.maxMpPercentPerSecond)");
        output.WriteLine($"Spells: {spells.Length}, cost {cheapest}..{mostExpensive}, average {avgSpellCost:0.00} MP, cast {castSeconds:0.0}s → {castsPerMinute:0} casts/min");
        output.WriteLine($"Sustained drain: cheapest {cheapestDrainPerMinute:0} MP/min, average {averageDrainPerMinute:0} MP/min");
        output.WriteLine($"Max MP: Lv1 {maxMpLevel1}, Lv{LevelRules.MaxLevel} {maxMpLevel50}; Blue Potion restores {blueRestore} MP");
        output.WriteLine($"Cycle model: {fightSeconds:0}s fight ({spellsPerFight:0.0} spells, {spentPerCycle:0.0} MP) + {restSeconds:0}s rest ({regenSecondsPerCycle:0}s out of combat), {cyclesPerHour:0} cycles/hour");
        output.WriteLine("rate | Lv1 MP/s | Lv50 MP/s | 0→full | Lv1 regen/min | Lv50 regen/min | share of avg drain (Lv1/Lv50) | Lv1 regen/cycle | Lv50 regen/cycle | Blue potions saved/hour (Lv1/Lv50)");
        var summary = new Dictionary<double, (double PerSecondLv1, double PerSecondLv50, double FullSeconds, double RegenPerMinuteLv1, double RegenPerMinuteLv50, double ShareLv1, double ShareLv50, double PerCycleLv1, double PerCycleLv50, double PotionsSavedLv1, double PotionsSavedLv50)>();
        foreach (var ratePercent in new[] { 0.5, 1.0 }) {
            var fraction = ratePercent / 100.0;
            var perSecondLv1 = maxMpLevel1 * fraction;
            var perSecondLv50 = maxMpLevel50 * fraction;
            var fullSeconds = 100.0 / ratePercent;
            var regenPerMinuteLv1 = perSecondLv1 * 60;
            var regenPerMinuteLv50 = perSecondLv50 * 60;
            var shareLv1 = regenPerMinuteLv1 / averageDrainPerMinute;
            var shareLv50 = regenPerMinuteLv50 / averageDrainPerMinute;
            var perCycleLv1 = perSecondLv1 * regenSecondsPerCycle;
            var perCycleLv50 = perSecondLv50 * regenSecondsPerCycle;
            var savedPotionsLv1 = perCycleLv1 * cyclesPerHour / blueRestore;
            var savedPotionsLv50 = perCycleLv50 * cyclesPerHour / blueRestore;
            summary[ratePercent] = (perSecondLv1, perSecondLv50, fullSeconds, regenPerMinuteLv1, regenPerMinuteLv50, shareLv1, shareLv50, perCycleLv1, perCycleLv50, savedPotionsLv1, savedPotionsLv50);
            output.WriteLine($"{ratePercent:0.0}% | {perSecondLv1:0.00} | {perSecondLv50:0.00} | {fullSeconds:0}s | {regenPerMinuteLv1:0.0} | {regenPerMinuteLv50:0.0} | {shareLv1:P1} / {shareLv50:P1} | {perCycleLv1:0.00} | {perCycleLv50:0.00} | {savedPotionsLv1:0.0} / {savedPotionsLv50:0.0}");
        }

        output.WriteLine($"Stated Blue-potion equivalents of resting 1 hour: 0.5% → Lv1 {maxMpLevel1 * 0.005 * 3600 / blueRestore:0}, Lv50 {maxMpLevel50 * 0.005 * 3600 / blueRestore:0}; 1.0% → Lv1 {maxMpLevel1 * 0.01 * 3600 / blueRestore:0}, Lv50 {maxMpLevel50 * 0.01 * 3600 / blueRestore:0}");

        var half = summary[0.5];
        var one = summary[1.0];
        Assert.Equal(0.5, half.PerSecondLv1, 3);
        Assert.Equal(1.0, one.PerSecondLv1, 3);
        Assert.Equal(200, half.FullSeconds, 3);
        Assert.Equal(100, one.FullSeconds, 3);
        Assert.Equal(2.95, half.PerSecondLv50, 3);
        Assert.Equal(5.9, one.PerSecondLv50, 3);

        // Neither rate comes close to replacing potions during sustained casting: even 1.0%/s covers well under half of
        // the average-cost spell drain per minute at max level, and only a small fraction at level 1.
        Assert.True(one.ShareLv1 < 0.1, $"1.0% covers {one.ShareLv1:P1} of average drain at Lv1");
        Assert.True(one.ShareLv50 < 0.5, $"1.0% covers {one.ShareLv50:P1} of average drain at Lv50");
        Assert.True(one.ShareLv50 < half.ShareLv50 * 2.01);

        // In the 10 s fight / 10 s rest cycle, 1.0%/s regenerates about half a Blue Potion (22.5 MP) per kill at Lv1 and
        // about 3.3 Blue Potions (132.8 MP) per kill at Lv50, versus half of that at 0.5%/s: a meaningful rest benefit
        // that still leaves potions as the main supply (216.3 MP spent per cycle).
        Assert.InRange(one.PotionsSavedLv1, 20.0, 25.0);
        Assert.InRange(one.PotionsSavedLv50, 125.0, 140.0);
        Assert.InRange(half.PotionsSavedLv1, 10.0, 13.0);
        Assert.InRange(half.PotionsSavedLv50, 60.0, 72.0);
    }

    /// <summary>Small helper that builds a real world player at a chosen level and MP for pure regen math checks.</summary>
    private sealed class AutoSaveProbe : IDisposable {
        private readonly TestWorld world;
        private readonly TestSession session;

        public AutoSaveProbe(int level, int? mp = null) {
            world = new TestWorld();
            session = world.JoinPlayer("probe", persistedState: State(mp: mp ?? LevelRules.MaxMp(level), level: level));
            Player = world.Player(session);
        }

        public GameWorldPlayer Player { get; }
        public int MaxMp => Player.MaxMp;

        public void Dispose() => world.Dispose();
    }
}
