using System.Collections.Generic;
using System.Threading.RateLimiting;
using Mmorpg.Network;
using Server.Helpers;
using Server.Utils;
using Server.World;

namespace Server.World.Game;

/// <summary>
/// Per-session avatar on a map: grid position, visibility set, ping samples, movement anti-cheat, optional spawn protection,
/// combat interrupt stunlock timing for movement validation, and one authoritative per-player inventory.
/// Connection callbacks may be cleared while the entity remains for reconnect grace.
/// </summary>
public class GameWorldPlayer : GameWorldActionableEntity {
    private Action<ServerMessage>? sendMessage;
    private Action<string?>? requestDisconnect;
    private readonly Action<WorldTransferDestination> requestWorldChange;
    /// <summary>Invoked when combat damage cancels a pending timed logout (clears session logout deadline and notifies the client).</summary>
    private readonly Action interruptLogoutDueToCombat;
    /// <summary>Other player ids currently considered within this client's view radius (server authority).</summary>
    private readonly HashSet<long> playersInRange = new();
    /// <summary>Monster ids currently within this client's view radius (server authority).</summary>
    private readonly HashSet<long> monstersInRange = new();
    /// <summary>NPC instance ids currently within this client's view radius (server authority).</summary>
    private readonly HashSet<long> npcsInRange = new();
    /// <summary>Ground effect ids currently within this client's view radius (server authority).</summary>
    private readonly HashSet<long> groundEffectsInRange = new();
    /// <summary>Top-most ground item ids currently within this client's view radius (server authority).</summary>
    private readonly HashSet<long> groundItemsInRange = new();
    private readonly MovementSpeedViolationCheckConfig movementSpeedViolationCheckConfig;
    /// <summary>Fraction of each base timing (ms) withheld in addition to <see cref="GetCappedPingVariance"/> for anti-cheat slack; from <c>Settings.json</c> <c>timings.antiHackTimingLagFactor</c>.</summary>
    private readonly double antiHackTimingLagFactor;
    private readonly PlayerPingTracker playerPingTracker;
    /// <summary>Sliding-window limiter for rapid successive moves; recreated when paralysis resets the window.</summary>
    private SlidingWindowRateLimiter movementSpeedViolations;

    /// <summary>Authoritative current HP; reduced by combat hits. Reset to <see cref="maxHp"/> on <see cref="SetInitialState"/>.</summary>
    private int hp;
    /// <summary>Authoritative max HP for this session; sent in <see cref="Mmorpg.Network.InitialState"/> and <see cref="Mmorpg.Network.HpUpdated"/>.</summary>
    private int maxHp;
    /// <summary>Authoritative current MP (Phase 2-1: stored and displayed; spells do not spend MP yet).</summary>
    private int mp;
    /// <summary>Authoritative max MP derived from level.</summary>
    private int maxMp;
    /// <summary>Character level; every growth stat is derived from it (<see cref="Server.Leveling.LevelRules"/>).</summary>
    private int level = 1;
    /// <summary>Experience toward the next level, never negative and capped at the next level's requirement.</summary>
    private int experience;
    private int movementSpeedMs = 220;
    /// <summary>Unix ms of the last accepted movement request for delta-based speed checks.</summary>
    private long lastMovementRequestMs;
    /// <summary>Ms since epoch of the last successful player attack damage delivery (scheduler callback); null until the first delivery this connection or after dash resets cadence.</summary>
    private long? lastPlayerAttackDamageDeliveredMs;
    private bool runningMode = true;
    private bool attackMode = true;
    /// <summary>While active, movement requests snap the player back without consuming violations.</summary>
    private DateTimeOffset? serverForcedParalysisUntil;
    /// <summary>When set and <c>now</c> is before this instant, the combat interrupt stunlock window is still active for movement checks.</summary>
    private DateTimeOffset? combatInterruptStunlockUntil;
    /// <summary>Until this instant, server rejects non-pickup player actions after an accepted <see cref="Mmorpg.Network.PlayerPickupRequested"/>; lockout duration uses animation ms minus lag factor and <see cref="GetCappedPingVariance"/>.</summary>
    private DateTimeOffset? pickupDurationUntil;
    /// <summary>Until this instant, server rejects other player actions after an accepted <see cref="Mmorpg.Network.PlayerBowStanceRequested"/>; lockout duration uses animation ms minus lag factor and <see cref="GetCappedPingVariance"/>.</summary>
    private DateTimeOffset? bowStanceDurationUntil;
    /// <summary>When true, movement is rejected until protection is cleared (timer or first move).</summary>
    private bool spawnProtection;
    /// <summary>Interrupt stunlock duration (ms) from the last combat hit; cleared when <see cref="combatInterruptStunlockUntil"/> elapses.</summary>
    private int stunlockDurationMs;
    /// <summary>Increments on each combat hit that is not <see cref="Server.AttackType.NoInterrupt"/>; pending player-attack callbacks compare against a captured snapshot.</summary>
    private int interruptedCount;
    /// <summary>Ms of monster stunlock when this player lands <see cref="Server.AttackType.Stun"/> and <see cref="GameWorldMonster.TryApplyStunlock"/> succeeds; clamped 100–2000.</summary>
    private int attackStunDurationMs = 500;
    /// <summary>Chebyshev cells: authoritative melee reach vs monsters (sent in <see cref="Mmorpg.Network.InitialState"/>).</summary>
    private int attackRangeCells = 3;
    /// <summary>Authoritative melee damage vs monsters: a GM override when set, otherwise the level's attack.</summary>
    private int damageOverride;
    /// <summary>Base time between melee attempts in ms; lag-compensation delay uses half this value.</summary>
    private int attackSpeedMs = 600;
    /// <summary>Full spell cast bar duration in ms; sent in <see cref="Mmorpg.Network.InitialState"/>; server clamps 200–2000.</summary>
    private int castSpeedMs = 1200;
    /// <summary>Persisted local-player hit mode selection mirrored back to the client UI; current combat validation still uses packet-provided attack type.</summary>
    private int attackType = (int)Server.AttackType.Stun;
    /// <summary>Persisted local-player preference for dash-attacks; currently mirrored to the client UI only.</summary>
    private bool allowDashAttack = true;
    /// <summary>Last spell selected by the player for the current cast flow; cleared on cancel or after the cast resolves.</summary>
    private int? requestedSpellId;
    /// <summary>Unix ms when the last accepted <see cref="Mmorpg.Network.SpellCastStartRequest"/> was processed; used for cast-request interval checks.</summary>
    private long? lastSpellCastStartMs;
    /// <summary>Server-authoritative bag and equipment state; persisted across logout and world transfer.</summary>
    private readonly InventoryManager inventoryManager;
    /// <summary>Phase 3-1: answers to shop requests already applied for this character, keyed by the client's request id.</summary>
    private readonly ShopRequestLedger shopLedger = new();
    /// <summary>0 = male, 1 = female; matches <see cref="Mmorpg.Network.PlayerGender"/>.</summary>
    private int genderValue;
    /// <summary>0 = light, 1 = tanned, 2 = dark; matches <see cref="Mmorpg.Network.PlayerSkinColor"/>.</summary>
    private int skinColorValue;
    /// <summary>Hair style index 0–7 (client Style 1–8).</summary>
    private int hairStyleIndex;
    /// <summary>Underwear palette index 0–7.</summary>
    private int underwearColorIndex;
    /// <summary>Client-supplied character display name from authenticate; persisted in <see cref="PlayerPersistenceState"/>.</summary>
    private string characterName = "";
    /// <summary>Set once when the server refuses an admin-only packet from this non-GM player, so the notice is not repeated per packet.</summary>
    private bool adminRejectionNotified;
    /// <summary>Monotonic counter bumped whenever state a save must persist changes (Phase 2-4 auto-save dirty tracking).</summary>
    private long saveRevision;
    /// <summary>
    /// Phase 3-1 money held by this character. Only the server writes it (<see cref="SetAdena"/>, <see cref="TryAddAdena"/>
    /// and <see cref="TrySpendAdena"/>, which enforce the non-negative and non-overflowing bounds), and no client packet
    /// carries an amount the server accepts.
    /// </summary>
    private long adena = Server.Economy.Adena.StartingBalance;
    /// <summary>Optional server callback invoked when <see cref="MarkStateDirty"/> runs, so the auto-save loop learns of the event promptly.</summary>
    private readonly Action<Guid>? stateDirtyNotification;
    /// <summary>Server time of the last damage this player dealt or took; null until the first combat action (Phase 2-4 MP regen).</summary>
    private DateTimeOffset? lastCombatActivityUtc;
    /// <summary>Fractional MP carried between out-of-combat regeneration ticks so a rate below 1 MP/s still accrues.</summary>
    private double manaRegenAccumulator;
    public Guid SessionId { get; }
    public long PlayerId { get; }

    protected override TemporaryEffectEntityKind EntityKind => TemporaryEffectEntityKind.Player;
    protected override long EntityId => PlayerId;
    public IReadOnlyCollection<long> PlayersInRange => playersInRange;
    public IReadOnlyCollection<long> MonstersInRange => monstersInRange;
    public IReadOnlyCollection<long> NpcsInRange => npcsInRange;
    public IReadOnlyCollection<long> GroundEffectsInRange => groundEffectsInRange;
    public IReadOnlyCollection<long> GroundItemsInRange => groundItemsInRange;

    public int Hp => hp;
    public int MaxHp => maxHp;
    /// <summary>Authoritative current MP.</summary>
    public int Mp => mp;
    /// <summary>Authoritative max MP for the current level.</summary>
    public int MaxMp => maxMp;
    /// <summary>Authoritative character level (server-decided, never taken from a client packet).</summary>
    public int Level => level;
    /// <summary>Experience accumulated toward the next level.</summary>
    public int Experience => experience;
    /// <summary>Experience still needed to reach the next level; 0 at max level.</summary>
    public int ExperienceToNextLevel => Server.Leveling.LevelRules.ExpToNext(level);
    /// <summary>Defense points for the current level (1 per 5 levels).</summary>
    public int Defense => Server.Leveling.LevelRules.DefensePoints(level);
    /// <summary>Incoming damage reduction percent for the current level.</summary>
    public int DamageReductionPercent => Server.Leveling.LevelRules.DamageReductionPercent(level);
    /// <summary>True when the character cannot gain another level.</summary>
    public bool IsMaxLevel => level >= Server.Leveling.LevelRules.MaxLevel;
    /// <summary>Counter bumped on every change a save must persist; lets tests and the auto-save loop see dirty state.</summary>
    public long SaveRevision => saveRevision;
    /// <summary>Adena (money) held by this character; always 0..<see cref="Server.Economy.Adena.MaxBalance"/>.</summary>
    public long Adena => adena;
    /// <summary>True when <see cref="hp"/> is below 1 (lethal threshold).</summary>
    public bool IsDead => hp < 1;
    public bool Disconnected { get; private set; }
    public bool RunningMode => runningMode;
    public bool AttackMode => attackMode;
    public int BaseMovementSpeedMs => movementSpeedMs;

    /// <summary>Final ms per tile (run/walk base with temporary-effect modifiers); matches client tile duration.</summary>
    public int MovementSpeedMs =>
        Math.Clamp(
            TemporaryEffectSpeedModifierMath.ApplyModifierSumToDurationMs(
                runningMode ? movementSpeedMs : movementSpeedMs * 2,
                temporaryEffectMovementSpeedModifierSum),
            100,
            1000);

    /// <summary>Base melee cadence ms from UI/persistence before temporary-effect modifiers.</summary>
    public int BaseAttackSpeedMs => attackSpeedMs;

    /// <summary>Base spell cast bar ms from UI/persistence before temporary-effect modifiers.</summary>
    public int BaseCastSpeedMs => castSpeedMs;
    public double PingVariance => playerPingTracker.PingVariance;
    public long LastPingTimeMs => playerPingTracker.LastPingTimeMs;
    public bool SpawnProtection => spawnProtection;
    /// <summary>Combat interrupt stunlock duration (ms) for the active window; 0 when not stunlocked.</summary>
    public int StunlockDurationMs => stunlockDurationMs;

    /// <summary>Generation counter for interrupting hits; <see cref="RegisterNonNoInterruptDamage"/> increments. Starts at 0; reset with connection state.</summary>
    public int InterruptedCount => interruptedCount;

    /// <summary>Chebyshev cells: authoritative melee reach vs monsters (sent in <see cref="Mmorpg.Network.InitialState"/>).</summary>
    public int AttackRange => attackRangeCells;

    /// <summary>Authoritative melee damage vs monsters: the GM override when one is set, otherwise the level's attack.</summary>
    public int Damage => damageOverride > 0 ? damageOverride : Server.Leveling.LevelRules.Attack(level);

    /// <summary>Effective time between melee attempts in ms (base + temporary-effect modifiers).</summary>
    public int AttackSpeedMs =>
        Math.Clamp(
            TemporaryEffectSpeedModifierMath.ApplyModifierSumToDurationMs(attackSpeedMs, temporaryEffectAttackSpeedModifierSum),
            200,
            2000);

    /// <summary>Monster stunlock duration (ms) for this player’s Stun hits; sent in <see cref="Mmorpg.Network.InitialState"/>.</summary>
    public int AttackStunDurationMs => attackStunDurationMs;

    /// <summary>Effective spell cast bar duration in ms (base + temporary-effect modifiers).</summary>
    public int CastSpeedMs =>
        Math.Clamp(
            TemporaryEffectSpeedModifierMath.ApplyModifierSumToDurationMs(castSpeedMs, temporaryEffectCastSpeedModifierSum),
            200,
            2000);
    /// <summary>Persisted local-player hit mode selection mirrored to the client UI.</summary>
    public int AttackType => attackType;
    /// <summary>Persisted local-player dash-attack toggle mirrored to the client UI.</summary>
    public bool AllowDashAttack => allowDashAttack;
    public int? RequestedSpellId => requestedSpellId;
    public InventoryManager InventoryManager => inventoryManager;

    /// <summary>Shop answers already produced for this character (idempotency ledger), touched only on the world thread.</summary>
    public ShopRequestLedger ShopLedger => shopLedger;

    /// <summary>
    /// NPC instance whose shop window this character has open; a purchase or sale must name the same instance. Cleared
    /// when the window is closed or the connection drops.
    /// </summary>
    public long? OpenShopNpcId { get; private set; }

    /// <summary>Records that the shop window of <paramref name="npcId"/> is open for this character.</summary>
    public void OpenShop(long npcId) {
        OpenShopNpcId = npcId;
    }

    /// <summary>Forgets the open shop window.</summary>
    public void CloseShop() {
        OpenShopNpcId = null;
    }

    /// <summary>0 = male, 1 = female; matches <see cref="Mmorpg.Network.PlayerGender"/>.</summary>
    public int GenderValue => genderValue;

    /// <summary>0 = light, 1 = tanned, 2 = dark; matches <see cref="Mmorpg.Network.PlayerSkinColor"/>.</summary>
    public int SkinColorValue => skinColorValue;

    /// <summary>Hair style index 0–7.</summary>
    public int HairStyleIndex => hairStyleIndex;

    /// <summary>Underwear palette index 0–7.</summary>
    public int UnderwearColorIndex => underwearColorIndex;

    /// <summary>Client-supplied character display name from authenticate; persisted with player saves.</summary>
    public string CharacterName => characterName;

    /// <summary>
    /// True only when this session authenticated with a network id listed in <c>Settings.json</c>
    /// <c>admin.gmNetworkIds</c>. Written from the authenticate/session handoff and refreshed from the server-resolved
    /// session flag on reconnect (<see cref="SetGmAuthority"/>); never settable from a client packet:
    /// <see cref="Server.Admin.GmAccess.RequiresAdmin"/> reads it before any admin-only handler runs.
    /// </summary>
    public bool IsGm { get; private set; }

    /// <summary>
    /// Replaces the GM authority of an existing in-world player with the server-side decision for the reattached
    /// session, so a reconnect cannot keep authority that was revoked (or miss authority that was granted).
    /// </summary>
    public void SetGmAuthority(bool isGm) {
        IsGm = isGm;
    }

    public GameWorldPlayer(
        Guid sessionId,
        Action<ServerMessage> sendMessage,
        Action<string?> requestDisconnect,
        Action<WorldTransferDestination> requestWorldChange,
        Action interruptLogoutDueToCombat,
        IReadOnlyDictionary<int, ItemConfig> itemsById,
        Server.MovementSpeedViolationCheckConfig violationCheckConfig,
        int pingVarianceSampleSize,
        double antiHackTimingLagFactor,
        bool isGm = false,
        Action<Guid>? stateDirtyNotification = null) {
        ArgumentNullException.ThrowIfNull(sendMessage);
        ArgumentNullException.ThrowIfNull(requestDisconnect);
        ArgumentNullException.ThrowIfNull(requestWorldChange);
        ArgumentNullException.ThrowIfNull(interruptLogoutDueToCombat);
        ArgumentNullException.ThrowIfNull(itemsById);
        ArgumentNullException.ThrowIfNull(violationCheckConfig);
        SessionId = sessionId;
        PlayerId = BitConverter.ToInt64(sessionId.ToByteArray(), 0);
        IsGm = isGm;
        this.stateDirtyNotification = stateDirtyNotification;
        this.interruptLogoutDueToCombat = interruptLogoutDueToCombat;
        this.requestWorldChange = requestWorldChange;
        this.movementSpeedViolationCheckConfig = violationCheckConfig;
        this.antiHackTimingLagFactor = antiHackTimingLagFactor;
        inventoryManager = new InventoryManager(itemsById);
        playerPingTracker = new PlayerPingTracker(pingVarianceSampleSize);
        movementSpeedViolations = CreateMovementSpeedViolationsLimiter(violationCheckConfig);
        SetFacingDirection(1);
        AttachConnection(sendMessage, requestDisconnect);
    }

    /// <summary>Builds a rate limiter from config segments-per-window settings.</summary>
    private static SlidingWindowRateLimiter CreateMovementSpeedViolationsLimiter(MovementSpeedViolationCheckConfig config) {
        return new SlidingWindowRateLimiter(new SlidingWindowRateLimiterOptions {
            PermitLimit = config.Limit,
            Window = TimeSpan.FromSeconds(config.Window),
            SegmentsPerWindow = config.SegmentsPerWindow,
        });
    }

    public void SetSpawnProtection(bool value) {
        spawnProtection = value;
    }

    public void AttachConnection(Action<ServerMessage> sendMessage, Action<string?> requestDisconnect) {
        ArgumentNullException.ThrowIfNull(sendMessage);
        ArgumentNullException.ThrowIfNull(requestDisconnect);

        this.sendMessage = sendMessage;
        this.requestDisconnect = requestDisconnect;
        Disconnected = false;
        ResetConnectionState();
    }

    public void DetachConnection() {
        sendMessage = null;
        requestDisconnect = null;
        Disconnected = true;
        CloseShop();
        ClearPlayersInRange();
        ResetConnectionState();
    }

    public void SetMovementSpeedMs(int ms) {
        var clamped = Math.Clamp(ms, 100, 500);
        if (movementSpeedMs == clamped) {
            return;
        }

        movementSpeedMs = clamped;
        InvalidateMovementCadenceBaselineAfterEffectiveSpeedChange();
    }

    public void SetRunningMode(bool value) {
        if (runningMode == value) {
            return;
        }

        runningMode = value;
        InvalidateMovementCadenceBaselineAfterEffectiveSpeedChange();
    }

    public void SetAttackMode(bool value) {
        attackMode = value;
    }

    /// <summary>Updates stunlock duration from the client UI when sync is enabled; clamps to 100–2000 ms.</summary>
    public void SetAttackStunDurationMs(int ms) {
        attackStunDurationMs = Math.Clamp(ms, 100, 2000);
    }

    /// <summary>Updates melee cadence from the client UI when sync is enabled; clamps to 200–2000 ms (matches client attack speed slider).</summary>
    public void SetAttackSpeedMs(int ms) {
        attackSpeedMs = Math.Clamp(ms, 200, 2000);
    }

    /// <summary>Updates melee reach from the client UI when sync is enabled; clamps to 1–20 cells.</summary>
    public void SetAttackRangeCells(int cells) {
        attackRangeCells = Math.Clamp(cells, 1, 20);
    }

    /// <summary>Updates melee damage vs monsters when a GM sets it; clamps to 0–1000 where 0 means "derive from level".</summary>
    public void SetAttackDamage(int value) {
        damageOverride = Math.Clamp(value, 0, 1000);
    }

    /// <summary>Updates spell cast duration from the client UI when sync is enabled; clamps to 200–2000 ms.</summary>
    public void SetCastSpeedMs(int ms) {
        castSpeedMs = Math.Clamp(ms, 200, 2000);
    }

    /// <summary>Updates the persisted local-player hit mode selection; invalid values fall back to <see cref="Server.AttackType.Stun"/>.</summary>
    public void SetAttackType(int value) {
        attackType = Enum.IsDefined(typeof(Server.AttackType), value)
            ? value
            : (int)Server.AttackType.Stun;
    }

    /// <summary>Updates the persisted local-player dash-attack preference mirrored to the client UI.</summary>
    public void SetAllowDashAttack(bool value) {
        allowDashAttack = value;
    }

    /// <summary>Sets gender, skin, hair, and underwear indices from client or persistence; clamps to wire ranges.</summary>
    public void SetAppearance(int gender, int skinColor, int hairIdx, int underwearIdx) {
        genderValue = gender is 0 or 1 ? gender : 0;
        skinColorValue = skinColor is >= 0 and <= 2 ? skinColor : 0;
        hairStyleIndex = Math.Clamp(hairIdx, 0, 7);
        underwearColorIndex = Math.Clamp(underwearIdx, 0, 7);
    }

    public void SetRequestedSpellId(int spellId) {
        requestedSpellId = spellId;
    }

    /// <summary>Records server time of the last accepted spell cast start (for <see cref="IsSpellCastTimingViolation"/>).</summary>
    public void RecordSpellCastStartTimeMs(long unixMs) {
        lastSpellCastStartMs = unixMs;
    }

    /// <summary>
    /// True when <paramref name="nowMs"/> is before <see cref="lastSpellCastStartMs"/> plus cast duration minus lag factor and capped ping variance, or when no start was recorded.
    /// </summary>
    /// <param name="actualElapsedSinceStartMs"><see cref="nowMs"/> minus <see cref="lastSpellCastStartMs"/> when a start was recorded; otherwise null.</param>
    public bool IsSpellCastTimingViolation(long nowMs, out double minIntervalMs, out double? actualElapsedSinceStartMs) {
        minIntervalMs = ComputeMinRequiredTimeMs(CastSpeedMs);
        if (!lastSpellCastStartMs.HasValue) {
            actualElapsedSinceStartMs = null;
            return true;
        }

        actualElapsedSinceStartMs = nowMs - lastSpellCastStartMs.Value;
        return nowMs < lastSpellCastStartMs.Value + minIntervalMs;
    }

    public void ClearRequestedSpell() {
        requestedSpellId = null;
    }

    /// <summary>Returns true only the first time it is called for this connection; used to send the admin-rejection notice once.</summary>
    public bool TryMarkAdminRejectionNotified() {
        if (adminRejectionNotified) {
            return false;
        }

        adminRejectionNotified = true;
        return true;
    }

    /// <summary>Clears pending spell selection and cast-start timing when the player takes combat damage that is not <see cref="Server.AttackType.NoInterrupt"/>.</summary>
    public void ClearSpellCastStateOnInterruptingDamage() {
        requestedSpellId = null;
        lastSpellCastStartMs = null;
    }

    /// <summary>
    /// Marks the player's persisted state as changed (experience, inventory, HP/MP, …) and notifies the server's
    /// auto-save tracker. Cheap: the notification only flips a dirty flag; the state itself is captured by the saver.
    /// </summary>
    public void MarkStateDirty() {
        saveRevision++;
        stateDirtyNotification?.Invoke(SessionId);
    }

    /// <summary>
    /// Replaces the adena balance with a clamped value and marks the character dirty. Returns <see langword="true"/> when
    /// the stored balance actually changed.
    /// </summary>
    public bool SetAdena(long value) {
        var clamped = Server.Economy.Adena.Clamp(value);
        if (clamped == adena) {
            return false;
        }

        adena = clamped;
        MarkStateDirty();
        return true;
    }

    /// <summary>
    /// Adds adena (a sale payout) without overflowing. Returns <see langword="false"/> and changes nothing when
    /// <paramref name="delta"/> is not positive or the balance is already at the cap.
    /// </summary>
    public bool TryAddAdena(long delta) {
        if (!Server.Economy.Adena.TryAdd(adena, delta, out var updated) || updated == adena) {
            return false;
        }

        adena = updated;
        MarkStateDirty();
        return true;
    }

    /// <summary>
    /// Spends adena (a purchase charge) only when the balance can pay the whole amount; otherwise the balance is
    /// untouched. Returns <see langword="true"/> when the balance changed.
    /// </summary>
    public bool TrySpendAdena(long cost) {
        if (!Server.Economy.Adena.TrySpend(adena, cost, out var updated)) {
            return false;
        }

        adena = updated;
        MarkStateDirty();
        return true;
    }

    /// <summary>Records that this player dealt or took damage at <paramref name="nowUtc"/> (combat state for MP regeneration).</summary>
    public void RecordCombatActivity(DateTimeOffset nowUtc) {
        lastCombatActivityUtc = nowUtc;
    }

    /// <summary>Server time of the last damage this player dealt or took; null until the first combat action.</summary>
    public DateTimeOffset? LastCombatActivityUtc => lastCombatActivityUtc;

    /// <summary>True while less than <paramref name="outOfCombatDelay"/> has passed since the last damage dealt or taken.</summary>
    public bool IsInCombat(DateTimeOffset nowUtc, TimeSpan outOfCombatDelay) {
        if (outOfCombatDelay <= TimeSpan.Zero || !lastCombatActivityUtc.HasValue) {
            return false;
        }

        return nowUtc < lastCombatActivityUtc.Value + outOfCombatDelay;
    }

    /// <summary>
    /// Applies one natural MP regeneration tick (Phase 2-4). While the player is in combat (or dead) nothing is restored
    /// and no fraction is carried; once out of combat, <paramref name="elapsed"/> seconds at
    /// <see cref="ManaRegenConfig.MaxMpPercentPerSecond"/> of max MP is added to a fractional accumulator and whole points
    /// are restored (clamped at max MP). Returns the MP actually restored this tick.
    /// </summary>
    public int TickManaRegen(DateTimeOffset nowUtc, TimeSpan elapsed, ManaRegenConfig policy) {
        ArgumentNullException.ThrowIfNull(policy);
        if (!policy.Enabled) {
            return 0;
        }

        if (IsInCombat(nowUtc, TimeSpan.FromSeconds(policy.OutOfCombatDelaySeconds))) {
            manaRegenAccumulator = 0;
            return 0;
        }

        return ApplyManaRegen(elapsed, policy);
    }

    /// <summary>Applies the out-of-combat regeneration math for <paramref name="elapsed"/> without the combat check.</summary>
    public int ApplyManaRegen(TimeSpan elapsed, ManaRegenConfig policy) {
        ArgumentNullException.ThrowIfNull(policy);
        if (!policy.Enabled || IsDead || elapsed <= TimeSpan.Zero || maxMp <= 0 || policy.MaxMpPercentPerSecond <= 0) {
            return 0;
        }

        if (mp >= maxMp) {
            manaRegenAccumulator = 0;
            return 0;
        }

        var raw = maxMp * (policy.MaxMpPercentPerSecond / 100.0) * elapsed.TotalSeconds;
        manaRegenAccumulator += raw;
        var whole = (int)Math.Floor(manaRegenAccumulator);
        if (whole <= 0) {
            return 0;
        }

        var restored = Math.Min(whole, maxMp - mp);
        manaRegenAccumulator -= whole;
        if (restored > 0) {
            mp += restored;
            MarkStateDirty();
        }

        if (mp >= maxMp) {
            manaRegenAccumulator = 0;
        }

        return restored;
    }

    /// <summary>Drops any fractional MP accrued between ticks (called while in combat so combat never banks regen).</summary>
    public void ResetManaRegenAccumulator() {
        manaRegenAccumulator = 0;
    }

    public void SetInitialState(int x, int y) {
        SetGridPosition(x, y);
        level = 1;
        experience = 0;
        maxHp = Server.Leveling.LevelRules.MaxHp(level);
        hp = maxHp;
        maxMp = Server.Leveling.LevelRules.MaxMp(level);
        mp = maxMp;
    }

    /// <summary>Applies persisted player-configurable settings after spawn creation while keeping clamp logic centralized in the existing setters.</summary>
    public void ApplyPersistedState(PlayerPersistenceState state) {
        ArgumentNullException.ThrowIfNull(state);
        SetMovementSpeedMs(state.MovementSpeedMs);
        SetCastSpeedMs(state.CastSpeedMs);
        SetAttackSpeedMs(state.AttackSpeedMs);
        SetAttackRangeCells(state.AttackRange);
        ApplyGrowthState(state);
        SetAttackStunDurationMs(state.StunDuration);
        SetAttackMode(state.AttackMode);
        SetRunningMode(state.RunMode);
        SetAttackType(state.AttackType);
        SetAllowDashAttack(state.AllowDashAttack);
        SetAppearance(state.GenderValue, state.SkinColorValue, state.HairStyleIndex, state.UnderwearColorIndex);
        if (state.FacingDirection.HasValue) {
            SetFacingDirection(state.FacingDirection.Value);
        }
        if (state.BagItems is not null || state.EquippedItems is not null) {
            inventoryManager.LoadFromPersistence(state.BagItems, state.EquippedItems);
            inventoryManager.TryUnequipAllGenderMismatchedEquipment(genderValue, out _);
        }
        if (!string.IsNullOrWhiteSpace(state.CharacterName)) {
            SetCharacterName(state.CharacterName);
        }
        // Phase 3-1: a save written before the shop existed has no Adena, which loads as 0; a hand-edited value is
        // clamped into the legal range instead of being trusted.
        adena = Server.Economy.Adena.Clamp(state.Adena ?? Server.Economy.Adena.StartingBalance);
    }

    /// <summary>Captures the current world-backed player settings and location for persistence.</summary>
    public PlayerPersistenceState CreatePersistenceState(string gameWorldId) {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameWorldId);
        return new PlayerPersistenceState(
            gameWorldId,
            posX,
            posY,
            movementSpeedMs,
            castSpeedMs,
            attackSpeedMs,
            attackRangeCells,
            Damage,
            attackStunDurationMs,
            attackType,
            attackMode,
            runningMode,
            allowDashAttack,
            genderValue,
            skinColorValue,
            hairStyleIndex,
            underwearColorIndex,
            FacingDirection,
            inventoryManager.CreatePersistedBagItems(),
            inventoryManager.CreatePersistedEquippedItems(),
            characterName,
            Level: level,
            Exp: experience,
            Hp: hp,
            Mp: mp,
            DamageOverride: damageOverride,
            Adena: adena);
    }

    /// <summary>
    /// Applies the stored growth state: level, experience, current HP/MP and the attack override. Values are clamped to
    /// the range the level allows, so a hand-edited or corrupted save cannot grant stats the server did not decide.
    /// </summary>
    private void ApplyGrowthState(PlayerPersistenceState state) {
        level = Server.Leveling.LevelRules.ClampLevel(state.Level ?? 1);
        maxHp = Server.Leveling.LevelRules.MaxHp(level);
        maxMp = Server.Leveling.LevelRules.MaxMp(level);
        experience = Math.Clamp(state.Exp ?? 0, 0, Server.Leveling.LevelRules.MaxExperienceAt(level));
        hp = Math.Clamp(state.Hp ?? maxHp, 0, maxHp);
        mp = Math.Clamp(state.Mp ?? maxMp, 0, maxMp);
        damageOverride = ResolveAttackOverride(state);
    }

    /// <summary>
    /// Reads the attack override out of a stored state. A save written before Phase 2-1 has no <c>DamageOverride</c>; its
    /// <c>Damage</c> was the fixed 100 every character had (so it becomes "derive from level"), while any other value can
    /// only have come from a GM slider and is kept as an override.
    /// </summary>
    private static int ResolveAttackOverride(PlayerPersistenceState state) {
        if (state.DamageOverride is int stored) {
            return Math.Clamp(stored, 0, 1000);
        }

        return state.Damage == Server.Leveling.LevelRules.BaseAttack || state.Damage <= 0
            ? 0
            : Math.Clamp(state.Damage, 1, 1000);
    }

    /// <summary>
    /// Adds experience and applies every level-up it earns (a single area kill can cross more than one level). Each
    /// level-up raises max HP/MP by the growth step, carries the increase into current HP/MP and adds the configured
    /// extra heal; at max level experience stops at the level's cap instead of overflowing.
    /// </summary>
    /// <returns>The levels reached, in order; empty when no level-up happened.</returns>
    public IReadOnlyList<int> AddExperience(int amount) {
        if (amount <= 0) {
            return Array.Empty<int>();
        }

        experience = (int)Math.Min(int.MaxValue, (long)experience + amount);
        var reached = new List<int>();
        while (level < Server.Leveling.LevelRules.MaxLevel && experience >= Server.Leveling.LevelRules.ExpToNext(level)) {
            experience -= Server.Leveling.LevelRules.ExpToNext(level);
            ApplyLevelUp();
            reached.Add(level);
        }

        experience = Math.Min(experience, Server.Leveling.LevelRules.MaxExperienceAt(level));
        MarkStateDirty();
        return reached;
    }

    /// <summary>Raises the level by one and moves HP/MP up by the growth step plus the level-up bonus heal.</summary>
    private void ApplyLevelUp() {
        var previousMaxHp = maxHp;
        var previousMaxMp = maxMp;
        level++;
        maxHp = Server.Leveling.LevelRules.MaxHp(level);
        maxMp = Server.Leveling.LevelRules.MaxMp(level);
        var hpGain = (maxHp - previousMaxHp) + maxHp * Server.Leveling.LevelRules.LevelUpBonusHealPercent / 100;
        var mpGain = (maxMp - previousMaxMp) + maxMp * Server.Leveling.LevelRules.LevelUpBonusHealPercent / 100;
        hp = Math.Min(maxHp, hp + hpGain);
        mp = Math.Min(maxMp, mp + mpGain);
    }

    /// <summary>Sets the display name from authenticate or loaded persistence.</summary>
    public void SetCharacterName(string name) {
        characterName = string.IsNullOrWhiteSpace(name) ? "" : name.Trim();
    }

    /// <summary>Subtracts damage from <see cref="hp"/> (floors at 0).</summary>
    public void ApplyDamage(int damage) {
        if (damage <= 0 || IsDead) {
            return;
        }

        var before = hp;
        hp = Math.Max(0, hp - damage);
        if (hp != before) {
            MarkStateDirty();
        }
    }

    /// <summary>True when this character can pay <paramref name="cost"/> MP right now (a cost of 0 or less is always affordable).</summary>
    public bool HasMpFor(int cost) => cost <= 0 || mp >= cost;

    /// <summary>
    /// Spends <paramref name="cost"/> MP for one resolved spell cast. Returns <see langword="false"/> and changes nothing when
    /// the character cannot afford it, so a refused cast never costs mana. The server is the only writer of <see cref="mp"/>.
    /// </summary>
    public bool TrySpendMp(int cost) {
        if (cost <= 0) {
            return true;
        }
        if (mp < cost) {
            return false;
        }

        mp -= cost;
        MarkStateDirty();
        return true;
    }

    /// <summary>True when current HP is already at the maximum, so an HP potion would do nothing.</summary>
    public bool IsAtFullHp => hp >= maxHp;

    /// <summary>True when current MP is already at the maximum, so an MP potion would do nothing.</summary>
    public bool IsAtFullMp => mp >= maxMp;

    /// <summary>
    /// Restores up to <paramref name="amount"/> HP, clamped at <see cref="maxHp"/>; returns the HP actually restored.
    /// A dead character stays dead: healing never revives, only <see cref="ApplyResurrection"/> does.
    /// </summary>
    public int RestoreHp(int amount) {
        if (amount <= 0 || IsDead) {
            return 0;
        }

        var before = hp;
        hp = Math.Min(maxHp, (int)Math.Min(int.MaxValue, (long)hp + amount));
        if (hp != before) {
            MarkStateDirty();
        }

        return hp - before;
    }

    /// <summary>Restores up to <paramref name="amount"/> MP, clamped at <see cref="maxMp"/>; returns the MP actually restored.</summary>
    public int RestoreMp(int amount) {
        if (amount <= 0) {
            return 0;
        }

        var before = mp;
        mp = Math.Min(maxMp, (int)Math.Min(int.MaxValue, (long)mp + amount));
        if (mp != before) {
            MarkStateDirty();
        }

        return mp - before;
    }

    /// <summary>Invoked from combat fan-out after HP loss; clears pending timed logout server-side when applicable.</summary>
    public void NotifyCombatDamageMayCancelLogout() {
        interruptLogoutDueToCombat();
    }

    /// <summary>Restores HP and MP to max after resurrection; clears dead state.</summary>
    public void ApplyResurrection() {
        var changed = hp != maxHp || mp != maxMp;
        hp = maxHp;
        mp = maxMp;
        if (changed) {
            MarkStateDirty();
        }
    }

    public void SetPosition(int x, int y) {
        SetGridPosition(x, y);
    }

    /// <summary>Applies server-side standstill: resets the violation limiter so the next window starts clean after <paramref name="until"/>.</summary>
    public void SetServerForcedParalysisUntil(DateTimeOffset until) {
        serverForcedParalysisUntil = until;
        movementSpeedViolations.Dispose();
        movementSpeedViolations = CreateMovementSpeedViolationsLimiter(movementSpeedViolationCheckConfig);
    }

    public bool IsServerForcedParalysisActive() {
        return serverForcedParalysisUntil.HasValue && DateTimeOffset.UtcNow < serverForcedParalysisUntil.Value;
    }

    /// <summary>Non-negative ping variance capped by <see cref="MovementSpeedViolationCheckConfig.MaxPingVariance"/>; used for movement speed and stunlock checks.</summary>
    public double GetCappedPingVariance() {
        return Math.Min(Math.Max(0, PingVariance), movementSpeedViolationCheckConfig.MaxPingVariance);
    }

    /// <summary>Minimum required time (ms) for <paramref name="baseMs"/> after subtracting <see cref="antiHackTimingLagFactor"/> and <see cref="GetCappedPingVariance"/>.</summary>
    private double ComputeMinRequiredTimeMs(int baseMs) {
        return Math.Max(0, baseMs - baseMs * antiHackTimingLagFactor - GetCappedPingVariance());
    }

    /// <summary>
    /// Expected minimum wall-clock gap (ms) between accepted movement steps for the player's current effective speed and lag slack.
    /// Exposed for diagnostics (<see cref="movementSpeedViolationCheckConfig.Verbose"/>).
    /// </summary>
    public double GetMovementCadenceMinRequiredMs() => ComputeMinRequiredTimeMs(MovementSpeedMs);

    /// <summary>
    /// Clears the last-movement timestamp so the next accepted step gets <c>deltaMs == 0</c> and skips cadence comparison.
    /// Required when <see cref="MovementSpeedMs"/> semantics change without a matching client gap (run/walk toggle, base speed change, or temporary movement-speed modifiers).
    /// </summary>
    private void InvalidateMovementCadenceBaselineAfterEffectiveSpeedChange() {
        lastMovementRequestMs = 0;
    }

    protected override void OnTemporaryEffectMovementSpeedModifierSumChanged() {
        InvalidateMovementCadenceBaselineAfterEffectiveSpeedChange();
    }

    /// <summary>True while <paramref name="nowUtc"/> is before pickup lockout ends; clears expired state.</summary>
    public bool IsPickupActionBlocking(DateTimeOffset nowUtc) {
        if (!pickupDurationUntil.HasValue) {
            return false;
        }

        if (nowUtc >= pickupDurationUntil.Value) {
            pickupDurationUntil = null;
            return false;
        }

        return true;
    }

    /// <summary>Starts pickup lockout: <paramref name="animationTimeMs"/> minus lag factor and <see cref="GetCappedPingVariance"/>, floored at zero.</summary>
    public void BeginPickupActionLockout(int animationTimeMs) {
        var durationMs = ComputeMinRequiredTimeMs(animationTimeMs);
        pickupDurationUntil = DateTimeOffset.UtcNow.AddMilliseconds(durationMs);
    }

    /// <summary>Clears pickup lockout when the player takes an interrupting combat hit (<see cref="AttackType"/> other than <see cref="AttackType.NoInterrupt"/>).</summary>
    public void ClearPickupActionLockout() {
        pickupDurationUntil = null;
    }

    /// <summary>True while bow stance lockout is active; clears expired state.</summary>
    public bool IsBowStanceActionBlocking(DateTimeOffset nowUtc) {
        if (!bowStanceDurationUntil.HasValue) {
            return false;
        }

        if (nowUtc >= bowStanceDurationUntil.Value) {
            bowStanceDurationUntil = null;
            return false;
        }

        return true;
    }

    /// <summary>Starts bow stance lockout: <paramref name="animationTimeMs"/> minus lag factor and <see cref="GetCappedPingVariance"/>, floored at zero.</summary>
    public void BeginBowStanceActionLockout(int animationTimeMs) {
        var durationMs = ComputeMinRequiredTimeMs(animationTimeMs);
        bowStanceDurationUntil = DateTimeOffset.UtcNow.AddMilliseconds(durationMs);
    }

    /// <summary>Clears bow stance lockout when the player takes an interrupting combat hit (<see cref="AttackType"/> other than <see cref="AttackType.NoInterrupt"/>).</summary>
    public void ClearBowStanceActionLockout() {
        bowStanceDurationUntil = null;
    }

    /// <summary>True while pickup or bow stance lockout blocks other player actions.</summary>
    public bool IsPickupOrBowStanceLockoutActive(DateTimeOffset nowUtc) {
        return IsPickupActionBlocking(nowUtc) || IsBowStanceActionBlocking(nowUtc);
    }

    /// <summary>Call when this player receives combat damage with an attack mode other than <see cref="Server.AttackType.NoInterrupt"/>.</summary>
    public void RegisterNonNoInterruptDamage() {
        interruptedCount++;
    }

    /// <summary>Starts or refreshes the interrupt stunlock window from a combat hit.</summary>
    public void RegisterCombatInterruptStunlock(int stunDurationMs) {
        if (stunDurationMs <= 0) {
            return;
        }

        stunlockDurationMs = stunDurationMs;
        combatInterruptStunlockUntil = DateTimeOffset.UtcNow.AddMilliseconds(stunDurationMs);
    }

    /// <summary>
    /// True when a movement request arrives before <c>stunlockDurationMs - stunlockDurationMs * antiHackTimingLagFactor - GetCappedPingVariance()</c> has elapsed since stunlock started.
    /// Clears stunlock state once <see cref="combatInterruptStunlockUntil"/> has passed.
    /// When returning <see langword="true"/>, <paramref name="cappedPingVariance"/> and <paramref name="requiredWaitMs"/> are set for logging.
    /// </summary>
    public bool IsMovementStunlockViolation(long nowUnixMs, out double cappedPingVariance, out double requiredWaitMs) {
        cappedPingVariance = 0;
        requiredWaitMs = 0;
        if (!combatInterruptStunlockUntil.HasValue) {
            return false;
        }

        var now = DateTimeOffset.FromUnixTimeMilliseconds(nowUnixMs);
        if (now >= combatInterruptStunlockUntil.Value) {
            combatInterruptStunlockUntil = null;
            stunlockDurationMs = 0;
            return false;
        }

        cappedPingVariance = GetCappedPingVariance();
        requiredWaitMs = ComputeMinRequiredTimeMs(stunlockDurationMs);
        if (requiredWaitMs <= 0) {
            return false;
        }

        var firstAllowedAt = combatInterruptStunlockUntil.Value.AddMilliseconds(-(cappedPingVariance + stunlockDurationMs * antiHackTimingLagFactor));
        return now < firstAllowedAt;
    }

    /// <summary>Milliseconds left until <see cref="combatInterruptStunlockUntil"/>; 0 when none or already elapsed.</summary>
    public int GetRemainingCombatStunlockMs(DateTimeOffset nowUtc) {
        if (!combatInterruptStunlockUntil.HasValue || nowUtc >= combatInterruptStunlockUntil.Value) {
            return 0;
        }

        var ms = (combatInterruptStunlockUntil.Value - nowUtc).TotalMilliseconds;
        return (int)Math.Max(0, Math.Min(int.MaxValue, ms));
    }

    /// <summary>
    /// Returns the ping delta (|delta - pingIntervalMs|) and updates last ping time.
    /// Returns null on the first ping when no previous time exists.
    /// </summary>
    public long? GetPingDeltaAndUpdateLastPingMs(int pingIntervalMs) {
        return playerPingTracker.RecordPingAndGetDelta(pingIntervalMs);
    }

    public long GetAndUpdateLastMovementRequestMs() {
        var currentMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var delta = lastMovementRequestMs == 0 ? 0 : currentMs - lastMovementRequestMs;
        lastMovementRequestMs = currentMs;
        return delta;
    }

    /// <summary>
    /// Returns false when <paramref name="deltaMs"/> is below the allowed minimum cadence too often (sliding window); caller applies paralysis.
    /// Otherwise returns true (accepted cadence, or forgiven within window).
    /// </summary>
    public bool CheckMovementSpeedViolation(long deltaMs) {
        var minRequiredMs = GetMovementCadenceMinRequiredMs();
        if (deltaMs >= minRequiredMs) {
            return true;
        }

        using var lease = movementSpeedViolations.AttemptAcquire(1);
        if (lease.IsAcquired) {
            if (movementSpeedViolationCheckConfig.Verbose) {
                Console.WriteLine(
                    $"[GameWorldPlayer:{PlayerId}] Movement speed violation forgiven (sliding window). " +
                    $"deltaMs={deltaMs} minRequiredMs={minRequiredMs:F1} effectiveMovementMs={MovementSpeedMs} runningMode={runningMode} baseMovementMs={movementSpeedMs}");
            }
            return true;
        }

        if (movementSpeedViolationCheckConfig.Verbose) {
            Console.WriteLine(
                $"[GameWorldPlayer:{PlayerId}] Movement speed violation limit exhausted → paralysis. " +
                $"deltaMs={deltaMs} minRequiredMs={minRequiredMs:F1} effectiveMovementMs={MovementSpeedMs} runningMode={runningMode} baseMovementMs={movementSpeedMs}");
        }

        return false;
    }

    /// <summary>
    /// If enough wall-clock time has passed since the last successful melee damage delivery (vs <see cref="AttackSpeedMs"/> minus lag factor and capped ping variance),
    /// records <paramref name="nowMs"/> as the new delivery time and returns <see langword="true"/>. Otherwise returns <see langword="false"/> without updating state.
    /// </summary>
    public bool TryRecordPlayerAttackDamageDelivery(long nowMs, out double minIntervalMs, out double elapsedSinceLastDeliveryMs) {
        minIntervalMs = ComputeMinRequiredTimeMs(AttackSpeedMs);
        elapsedSinceLastDeliveryMs = 0;
        if (lastPlayerAttackDamageDeliveredMs.HasValue) {
            elapsedSinceLastDeliveryMs = nowMs - lastPlayerAttackDamageDeliveredMs.Value;
            if (elapsedSinceLastDeliveryMs < minIntervalMs) {
                return false;
            }
        }

        lastPlayerAttackDamageDeliveredMs = nowMs;
        return true;
    }

    /// <summary>Clears the last recorded player attack damage delivery so the next regular attack does not inherit cadence timing from a dash hit.</summary>
    public void ClearLastPlayerAttackDamageDeliveryTime() {
        lastPlayerAttackDamageDeliveredMs = null;
    }

    public void Send(ServerMessage message) {
        ArgumentNullException.ThrowIfNull(message);
        if (Disconnected || sendMessage is null) {
            return;
        }

        sendMessage(message);
    }

    public bool IsPlayerInRange(long playerId) {
        return playersInRange.Contains(playerId);
    }

    public bool AddPlayerInRange(long playerId) {
        return playersInRange.Add(playerId);
    }

    public bool RemovePlayerInRange(long playerId) {
        return playersInRange.Remove(playerId);
    }

    public void ReplacePlayersInRange(IEnumerable<long> playerIds) {
        ArgumentNullException.ThrowIfNull(playerIds);

        playersInRange.Clear();
        foreach (var playerId in playerIds) {
            playersInRange.Add(playerId);
        }
    }

    public void ClearPlayersInRange() {
        playersInRange.Clear();
    }

    public bool IsMonsterInRange(long monsterId) {
        return monstersInRange.Contains(monsterId);
    }

    public bool AddMonsterInRange(long monsterId) {
        return monstersInRange.Add(monsterId);
    }

    public bool RemoveMonsterInRange(long monsterId) {
        return monstersInRange.Remove(monsterId);
    }

    public void ReplaceMonstersInRange(IEnumerable<long> monsterIds) {
        ArgumentNullException.ThrowIfNull(monsterIds);

        monstersInRange.Clear();
        foreach (var monsterId in monsterIds) {
            monstersInRange.Add(monsterId);
        }
    }

    public void ClearMonstersInRange() {
        monstersInRange.Clear();
    }

    public bool IsNpcInRange(long npcId) {
        return npcsInRange.Contains(npcId);
    }

    public bool AddNpcInRange(long npcId) {
        return npcsInRange.Add(npcId);
    }

    public bool RemoveNpcInRange(long npcId) {
        return npcsInRange.Remove(npcId);
    }

    public void ReplaceNpcsInRange(IEnumerable<long> npcIds) {
        ArgumentNullException.ThrowIfNull(npcIds);

        npcsInRange.Clear();
        foreach (var npcId in npcIds) {
            npcsInRange.Add(npcId);
        }
    }

    public void ClearNpcsInRange() {
        npcsInRange.Clear();
    }

    public bool IsGroundEffectInRange(long groundEffectId) {
        return groundEffectsInRange.Contains(groundEffectId);
    }

    public bool AddGroundEffectInRange(long groundEffectId) {
        return groundEffectsInRange.Add(groundEffectId);
    }

    public bool RemoveGroundEffectInRange(long groundEffectId) {
        return groundEffectsInRange.Remove(groundEffectId);
    }

    public void ReplaceGroundEffectsInRange(IEnumerable<long> groundEffectIds) {
        ArgumentNullException.ThrowIfNull(groundEffectIds);

        groundEffectsInRange.Clear();
        foreach (var groundEffectId in groundEffectIds) {
            groundEffectsInRange.Add(groundEffectId);
        }
    }

    public void ClearGroundEffectsInRange() {
        groundEffectsInRange.Clear();
    }

    public bool IsGroundItemInRange(long groundItemUid) {
        return groundItemsInRange.Contains(groundItemUid);
    }

    public bool AddGroundItemInRange(long groundItemUid) {
        return groundItemsInRange.Add(groundItemUid);
    }

    public bool RemoveGroundItemInRange(long groundItemUid) {
        return groundItemsInRange.Remove(groundItemUid);
    }

    public void ReplaceGroundItemsInRange(IEnumerable<long> groundItemUids) {
        ArgumentNullException.ThrowIfNull(groundItemUids);

        groundItemsInRange.Clear();
        foreach (var groundItemUid in groundItemUids) {
            groundItemsInRange.Add(groundItemUid);
        }
    }

    public void ClearGroundItemsInRange() {
        groundItemsInRange.Clear();
    }

    protected override int GetEffectiveMovementSpeedMsForBroadcast() => MovementSpeedMs;

    protected override int GetEffectiveAttackSpeedMsForBroadcast() => AttackSpeedMs;

    protected override int? GetEffectiveCastSpeedMsForBroadcast() => CastSpeedMs;

    /// <summary>Fills <see cref="PlayerEnteredRange.ActiveTemporaryEffects"/> for visibility snapshots.</summary>
    public void FillActiveTemporaryEffects(PlayerEnteredRange snapshot) {
        ArgumentNullException.ThrowIfNull(snapshot);
        CopyActiveTemporaryEffectTypesTo(snapshot.ActiveTemporaryEffects);
    }

    public void RequestDisconnect(string? message = null) {
        if (Disconnected || requestDisconnect is null) {
            return;
        }

        requestDisconnect(message);
    }

    public void RequestWorldChange(WorldTransferDestination destination) {
        if (Disconnected) {
            return;
        }

        requestWorldChange(destination);
    }

    /// <summary>Clears per-connection timing/ping state after reconnect or detach.</summary>
    private void ResetConnectionState() {
        lastMovementRequestMs = 0;
        lastPlayerAttackDamageDeliveredMs = null;
        playerPingTracker.Reset();
        combatInterruptStunlockUntil = null;
        stunlockDurationMs = 0;
        interruptedCount = 0;
        pickupDurationUntil = null;
        bowStanceDurationUntil = null;
        lastSpellCastStartMs = null;
    }
}
