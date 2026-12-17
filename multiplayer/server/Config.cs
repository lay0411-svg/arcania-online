using System.Text.Json;
using Mmorpg.Network;
using Server.Leveling;
using Server.Utils;

namespace Server;

/// <summary>
/// Loads JSON configuration from the <c>Config/</c> directory next to the process working directory.
/// Validates <see cref="SettingsConfig"/> invariants after deserialization.
/// </summary>
public static class Config {
    /// <summary>
    /// Upper bound for one spell's <c>mpCost</c>. The highest max MP the level curve reaches is 590, so a thousand is a
    /// generous ceiling that still catches a fat-fingered config value before it becomes an uncastable spell.
    /// </summary>
    public const int MaxSpellMpCost = 1_000;

    /// <summary>
    /// Upper bound for one consumable's <c>restoreHp</c> / <c>restoreMp</c>. The restore is clamped at the player's maximum
    /// anyway; the bound only rejects a value that could never be intended.
    /// </summary>
    public const int MaxItemRestore = 100_000;

    /// <summary>
    /// Upper bound for one drop entry's <c>maxQuantity</c> (Phase 2-3). A drop row that asks for more than this is a
    /// configuration mistake: one corpse should never hand out a bag-filling stack.
    /// </summary>
    public const int MaxDropQuantity = 1_000;

    /// <summary>Highest accepted value of a drop row's <c>chance</c> (1.0 = every kill drops it).</summary>
    public const double MaxDropChance = 1.0;

    /// <summary>
    /// Largest accepted <c>inventory.pickupRangeCells</c>. Pickup is meant to be an adjacent-cell action; a bigger range
    /// would let a client vacuum a whole screen and would stop matching what the player can see they are standing on.
    /// </summary>
    public const int MaxPickupRangeCells = 3;

    /// <summary>Largest accepted <c>monsterDefaults.dropRate</c> multiplier (a fat-fingered rate would flood the map with loot).</summary>
    public const double MaxMonsterDropRate = 10.0;

    /// <summary>Largest accepted automatic-save interval in seconds (Phase 2-4).</summary>
    public const int MaxAutoSaveIntervalSeconds = 3600;

    /// <summary>
    /// Largest accepted price for one shop row (Phase 3-1), in adena. A single unit of any catalog item costs far less
    /// than this; the bound exists so a typo (an extra zero, a misplaced exponent) fails at startup instead of
    /// silently making an item unbuyable or a sale a jackpot.
    /// </summary>
    public const long MaxShopPrice = 1_000_000_000L;

    /// <summary>
    /// Largest quantity one purchase or sale request may name (Phase 3-1). Above this the request is refused as an
    /// invalid quantity before any item or coin moves; the bag's own stack limit still applies on top.
    /// </summary>
    public const int MaxShopTransactionQuantity = 9_999;

    /// <summary>Deserializer options shared by all config file loads.</summary>
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    /// <summary>Reads a JSON file from <c>Config/{fileName}</c> and deserializes it, or throws if null.</summary>
    private static async Task<T> LoadJsonAsync<T>(string fileName, string description) where T : class {
        var path = Path.Combine(Directory.GetCurrentDirectory(), "Config", fileName);
        var json = await File.ReadAllTextAsync(path);
        return JsonSerializer.Deserialize<T>(json, JsonOptions)
            ?? throw new InvalidOperationException($"Failed to load {description} from {path}.");
    }

    public static Task<GameWorldConfig[]> LoadGameWorldsConfig() =>
        LoadJsonAsync<GameWorldConfig[]>("GameWorlds.json", "game worlds");

    public static Task<MonsterConfig[]> LoadMonstersConfig() =>
        LoadJsonAsync<MonsterConfig[]>("Monsters.json", "monsters");

    /// <summary>Reads <c>Config/Levels.json</c>, the fixed level-by-level experience table (Phase 2-1).</summary>
    public static Task<LevelTableConfig> LoadLevelsConfig() =>
        LoadJsonAsync<LevelTableConfig>("Levels.json", "levels");

    public static Task<SpellConfig[]> LoadSpellsConfig() =>
        LoadJsonAsync<SpellConfig[]>("Spells.json", "spells");

    public static Task<ItemConfig[]> LoadItemsConfig() =>
        LoadJsonAsync<ItemConfig[]>("Items.json", "items");

    /// <summary>Reads <c>Config/DropTables.json</c>, the shared monster drop tables (Phase 2-3).</summary>
    public static Task<MonsterDropTableConfig[]> LoadDropTablesConfig() =>
        LoadJsonAsync<MonsterDropTableConfig[]>("DropTables.json", "drop tables");

    public static Task<NpcConfig[]> LoadNpcsConfig() =>
        LoadJsonAsync<NpcConfig[]>("NPCs.json", "npcs");

    /// <summary>Reads <c>Config/Shops.json</c>, the NPC shop catalog (Phase 3-1).</summary>
    public static Task<ShopConfig[]> LoadShopsConfig() =>
        LoadJsonAsync<ShopConfig[]>("Shops.json", "shops");

    /// <summary>Validates NPC catalog entries and builds id lookup for summon and <see cref="Mmorpg.Network.InitialState"/> directory.</summary>
    public static IReadOnlyDictionary<int, NpcConfig> BuildNpcCatalog(NpcConfig[] npcs) {
        ArgumentNullException.ThrowIfNull(npcs);
        if (npcs.Length == 0) {
            return new Dictionary<int, NpcConfig>();
        }

        var idSet = new HashSet<int>();
        for (var i = 0; i < npcs.Length; i++) {
            var n = npcs[i];
            if (string.IsNullOrWhiteSpace(n.Name)) {
                throw new InvalidOperationException($"NPCs.json entry at index {i} has an empty name.");
            }
            if (!idSet.Add(n.Id)) {
                throw new InvalidOperationException($"Duplicate NPC id {n.Id} in NPCs.json.");
            }
        }

        for (var i = 0; i < npcs.Length; i++) {
            if (!idSet.Contains(i)) {
                throw new InvalidOperationException(
                    $"NPCs.json ids must be the contiguous range 0..{npcs.Length - 1} (missing id {i}).");
            }
        }

        return npcs.ToDictionary(n => n.Id);
    }

    /// <summary>
    /// Validates <c>Config/Shops.json</c> (Phase 3-1) and resolves the two lookups the world needs: shops by id, and the
    /// shop each NPC catalog id opens.
    /// </summary>
    /// <remarks>
    /// Everything a shop references is checked before any world starts, so a bad price file fails the boot instead of
    /// turning into a runtime "the window is empty" or an item nobody can sell. Rows additionally prove they resolve to a
    /// real item and carry at least one non-zero price.
    /// </remarks>
    public static ShopCatalog BuildShopCatalog(
        ShopConfig[] shops,
        IReadOnlyDictionary<int, ItemConfig> itemsById,
        IReadOnlyDictionary<int, NpcConfig> npcsById) {
        ArgumentNullException.ThrowIfNull(shops);
        ArgumentNullException.ThrowIfNull(itemsById);
        ArgumentNullException.ThrowIfNull(npcsById);

        var shopsById = new Dictionary<string, ShopConfig>(StringComparer.Ordinal);
        var shopsByNpcCatalogId = new Dictionary<int, ShopConfig>();
        var rowsByShopAndItem = new Dictionary<(string ShopId, int ItemId), ShopItemConfig>();
        for (var i = 0; i < shops.Length; i++) {
            var shop = shops[i];
            if (string.IsNullOrWhiteSpace(shop.Id)) {
                throw new InvalidOperationException($"Shops.json entry at index {i} has an empty id.");
            }
            if (string.IsNullOrWhiteSpace(shop.Name)) {
                throw new InvalidOperationException($"Shops.json shop '{shop.Id}' has an empty name.");
            }
            if (!shopsById.TryAdd(shop.Id, shop)) {
                throw new InvalidOperationException($"Duplicate shop id '{shop.Id}' in Shops.json.");
            }
            if (shop.NpcCatalogIds is null || shop.NpcCatalogIds.Length == 0) {
                throw new InvalidOperationException($"Shops.json shop '{shop.Id}' names no NPC (npcCatalogIds is empty).");
            }
            if (shop.Items is null || shop.Items.Length == 0) {
                throw new InvalidOperationException($"Shops.json shop '{shop.Id}' has no items.");
            }

            foreach (var npcCatalogId in shop.NpcCatalogIds) {
                if (!npcsById.ContainsKey(npcCatalogId)) {
                    throw new InvalidOperationException(
                        $"Shops.json shop '{shop.Id}' names npcCatalogId {npcCatalogId}, which is not defined in NPCs.json.");
                }
                if (!shopsByNpcCatalogId.TryAdd(npcCatalogId, shop)) {
                    throw new InvalidOperationException(
                        $"NPC catalog id {npcCatalogId} opens more than one shop in Shops.json.");
                }
            }

            foreach (var item in shop.Items) {
                if (!itemsById.TryGetValue(item.ItemId, out var itemDef)) {
                    throw new InvalidOperationException(
                        $"Shops.json shop '{shop.Id}' lists itemId {item.ItemId}, which is not defined in Items.json.");
                }
                if (item.BuyPrice < 0 || item.BuyPrice > MaxShopPrice) {
                    throw new InvalidOperationException(
                        $"Shops.json shop '{shop.Id}' item {item.ItemId} ({itemDef.Name}) has buyPrice {item.BuyPrice}; expected 0..{MaxShopPrice}.");
                }
                if (item.SellPrice < 0 || item.SellPrice > MaxShopPrice) {
                    throw new InvalidOperationException(
                        $"Shops.json shop '{shop.Id}' item {item.ItemId} ({itemDef.Name}) has sellPrice {item.SellPrice}; expected 0..{MaxShopPrice}.");
                }
                if (item.BuyPrice == 0 && item.SellPrice == 0) {
                    throw new InvalidOperationException(
                        $"Shops.json shop '{shop.Id}' item {item.ItemId} ({itemDef.Name}) has neither a buyPrice nor a sellPrice.");
                }
                if (!rowsByShopAndItem.TryAdd((shop.Id, item.ItemId), item)) {
                    throw new InvalidOperationException(
                        $"Shops.json shop '{shop.Id}' lists item {item.ItemId} twice.");
                }
            }
        }

        return new ShopCatalog(shopsById, shopsByNpcCatalogId, rowsByShopAndItem);
    }

    /// <summary>Validates monster entries and builds sprite and numeric-id lookup tables used by summon and dwell spawning.</summary>
    public static (IReadOnlyDictionary<string, MonsterConfig> BySprite, IReadOnlyDictionary<int, MonsterConfig> ById) BuildMonsterCatalog(MonsterConfig[] monsters) {
        ArgumentNullException.ThrowIfNull(monsters);
        if (monsters.Length == 0) {
            return (
                new Dictionary<string, MonsterConfig>(StringComparer.OrdinalIgnoreCase),
                new Dictionary<int, MonsterConfig>());
        }

        var idSet = new HashSet<int>();
        for (var i = 0; i < monsters.Length; i++) {
            var m = monsters[i];
            if (string.IsNullOrWhiteSpace(m.Name)) {
                throw new InvalidOperationException($"Monsters.json entry at index {i} has an empty name.");
            }
            if (string.IsNullOrWhiteSpace(m.Sprite)) {
                throw new InvalidOperationException($"Monsters.json entry at index {i} has an empty sprite.");
            }
            if (m.MovementSpeed < 0) {
                throw new InvalidOperationException($"Monsters.json entry at index {i} has negative movementSpeed ({m.MovementSpeed}).");
            }
            if (!idSet.Add(m.Id)) {
                throw new InvalidOperationException($"Duplicate monster id {m.Id} in Monsters.json.");
            }
            if (m.ChaseDistance is int cd && cd < 0) {
                throw new InvalidOperationException($"Monsters.json entry at index {i} has negative chaseDistance ({cd}).");
            }
            if (m.ChaseMaxDistance is int cmd && cmd < 0) {
                throw new InvalidOperationException($"Monsters.json entry at index {i} has negative chaseMaxDistance ({cmd}).");
            }
            if (m.AttackRange is int ar && ar < 0) {
                throw new InvalidOperationException($"Monsters.json entry at index {i} has negative attackRange ({ar}).");
            }
            if (m.AttackSpeed is int asp && asp <= 0) {
                throw new InvalidOperationException($"Monsters.json entry at index {i} has non-positive attackSpeed ({asp}).");
            }
            if (m.AttackDamageMin is int dmin && m.AttackDamageMax is int dmax && dmin > dmax) {
                throw new InvalidOperationException(
                    $"Monsters.json entry at index {i} has attackDamageMin ({dmin}) greater than attackDamageMax ({dmax}).");
            }
            if (m.AttackRecoveryTime is int art && art < 0) {
                throw new InvalidOperationException($"Monsters.json entry at index {i} has negative attackRecoveryTime ({art}).");
            }
            if (m.MinIdleTime is int mint && mint < 0) {
                throw new InvalidOperationException($"Monsters.json entry at index {i} has negative minIdleTime ({mint}).");
            }
            if (m.MaxIdleTime is int maxit && maxit < 0) {
                throw new InvalidOperationException($"Monsters.json entry at index {i} has negative maxIdleTime ({maxit}).");
            }
            if (m.MinIdleTime is int mint2 && m.MaxIdleTime is int maxit2 && mint2 > maxit2) {
                throw new InvalidOperationException(
                    $"Monsters.json entry at index {i} has minIdleTime ({mint2}) greater than maxIdleTime ({maxit2}).");
            }
            if (m.AttackType is int aty && aty != (int)AttackType.NoInterrupt && aty != (int)AttackType.Interrupt && aty != (int)AttackType.Stun && aty != (int)AttackType.Knockback) {
                throw new InvalidOperationException(
                    $"Monsters.json entry at index {i} has attackType ({aty}); expected {(int)AttackType.NoInterrupt}, {(int)AttackType.Interrupt}, {(int)AttackType.Stun}, or {(int)AttackType.Knockback}.");
            }
            if (m.Allegiance is int allegiance &&
                allegiance != (int)MonsterAllegiance.Hostile &&
                allegiance != (int)MonsterAllegiance.Neutral &&
                allegiance != (int)MonsterAllegiance.Friendly) {
                throw new InvalidOperationException(
                    $"Monsters.json entry at index {i} has allegiance ({allegiance}); expected {(int)MonsterAllegiance.Hostile}, {(int)MonsterAllegiance.Neutral}, or {(int)MonsterAllegiance.Friendly}.");
            }
            if (m.AttackStunDuration is int asd && asd < 0) {
                throw new InvalidOperationException($"Monsters.json entry at index {i} has negative attackStunDuration ({asd}).");
            }
            if (m.Hp is int hpp && hpp <= 0) {
                throw new InvalidOperationException($"Monsters.json entry at index {i} has non-positive hp ({hpp}).");
            }
            if (m.CorpseDecayTime is int cdt && cdt < 0) {
                throw new InvalidOperationException($"Monsters.json entry at index {i} has negative corpseDecayTime ({cdt}).");
            }
            if (m.RespawnTime is int rt && rt < 0) {
                throw new InvalidOperationException($"Monsters.json entry at index {i} has negative respawnTime ({rt}).");
            }
            if (m.Exp is int exp && exp < 0) {
                throw new InvalidOperationException($"Monsters.json entry at index {i} has negative exp ({exp}).");
            }
            if (m.Spells is { Length: > 0 } spellList) {
                for (var s = 0; s < spellList.Length; s++) {
                    var e = spellList[s];
                    if (e.CastProbability < 0 || e.CastProbability > 1) {
                        throw new InvalidOperationException(
                            $"Monsters.json entry at index {i} spells[{s}] has castProbability ({e.CastProbability}); expected 0..1.");
                    }
                }
            }
        }

        for (var i = 0; i < monsters.Length; i++) {
            if (!idSet.Contains(i)) {
                throw new InvalidOperationException(
                    $"Monsters.json ids must be the contiguous range 0..{monsters.Length - 1} (missing id {i}).");
            }
        }

        var byId = monsters.ToDictionary(m => m.Id);
        var bySprite = monsters
            .GroupBy(m => m.Sprite.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        return (bySprite, byId);
    }

    /// <summary>Ensures each monster <c>spells</c> entry references a defined spell and rejects <see cref="DamageType.GroundEffect"/> (monster ground effects are not implemented).</summary>
    public static void ValidateMonsterSpellReferences(IReadOnlyDictionary<int, MonsterConfig> monstersById, IReadOnlyDictionary<int, SpellConfig> spellsById) {
        ArgumentNullException.ThrowIfNull(monstersById);
        ArgumentNullException.ThrowIfNull(spellsById);
        foreach (var kv in monstersById) {
            var m = kv.Value;
            if (m.Spells is not { Length: > 0 } spellList) {
                continue;
            }

            for (var s = 0; s < spellList.Length; s++) {
                var e = spellList[s];
                if (!spellsById.TryGetValue(e.SpellId, out var spell)) {
                    throw new InvalidOperationException(
                        $"Monsters.json entry id {m.Id} spells[{s}] references unknown spellId {e.SpellId}.");
                }

                if (!spell.DamageType.HasValue) {
                    throw new InvalidOperationException(
                        $"Monsters.json entry id {m.Id} spells[{s}] uses buff spell {e.SpellId} ({spell.Name}); monster spells cannot use buff spells.");
                }

                if (spell.DamageType == (int)DamageType.GroundEffect) {
                    throw new InvalidOperationException(
                        $"Monsters.json entry id {m.Id} spells[{s}] uses spellId {e.SpellId} ({spell.Name}) with GroundEffect; monster spells cannot use ground-effect spells.");
                }
            }
        }
    }

    /// <summary>Validates <c>DropTables.json</c> and builds the id lookup used by monster spawn and drop rolls.</summary>
    public static IReadOnlyDictionary<string, MonsterDropTableConfig> BuildDropTableCatalog(MonsterDropTableConfig[] tables) {
        ArgumentNullException.ThrowIfNull(tables);
        var byId = new Dictionary<string, MonsterDropTableConfig>(StringComparer.Ordinal);
        for (var i = 0; i < tables.Length; i++) {
            var table = tables[i];
            if (string.IsNullOrWhiteSpace(table.Id)) {
                throw new InvalidOperationException($"DropTables.json entry at index {i} has an empty id.");
            }

            var tableId = table.Id.Trim();
            if (!byId.TryAdd(tableId, table)) {
                throw new InvalidOperationException($"Duplicate drop table id '{tableId}' in DropTables.json.");
            }

            ValidateDropEntries($"DropTables.json table '{tableId}'", table.Entries);
        }

        return byId;
    }

    /// <summary>
    /// Ensures every monster's drop configuration is usable: a monster points at one existing table <em>or</em> carries its
    /// own rows (never both), and every row refers to an item that exists in <c>Items.json</c>.
    /// </summary>
    public static void ValidateMonsterDropReferences(
        IReadOnlyDictionary<int, MonsterConfig> monstersById,
        IReadOnlyDictionary<string, MonsterDropTableConfig> dropTablesById,
        IReadOnlyDictionary<int, ItemConfig> itemsById) {
        ArgumentNullException.ThrowIfNull(monstersById);
        ArgumentNullException.ThrowIfNull(dropTablesById);
        ArgumentNullException.ThrowIfNull(itemsById);

        foreach (var kv in monstersById) {
            var monster = kv.Value;
            var hasInlineDrops = monster.Drops is { Length: > 0 };
            var hasTable = !string.IsNullOrWhiteSpace(monster.DropTable);
            if (hasInlineDrops && hasTable) {
                throw new InvalidOperationException(
                    $"Monsters.json entry id {monster.Id} defines both drops and dropTable; use one of them.");
            }

            if (hasInlineDrops) {
                ValidateDropEntries($"Monsters.json entry id {monster.Id} drops", monster.Drops);
            }

            if (!hasTable) {
                continue;
            }

            var tableId = monster.DropTable!.Trim();
            if (!dropTablesById.TryGetValue(tableId, out var table)) {
                throw new InvalidOperationException(
                    $"Monsters.json entry id {monster.Id} references unknown dropTable '{tableId}'.");
            }

            foreach (var entry in table.Entries) {
                if (!itemsById.ContainsKey(entry.ItemId)) {
                    throw new InvalidOperationException(
                        $"DropTables.json table '{table.Id}' references unknown itemId {entry.ItemId} (used by Monsters.json entry id {monster.Id}).");
                }
            }
        }
    }

    /// <summary>
    /// Resolves each monster's effective drop rows once at startup: its inline <c>drops</c> when present, otherwise the
    /// rows of the table it names. Monsters without either resolve to an empty list and never drop anything.
    /// </summary>
    public static IReadOnlyDictionary<int, MonsterDropEntryConfig[]> ResolveMonsterDrops(
        IReadOnlyDictionary<int, MonsterConfig> monstersById,
        IReadOnlyDictionary<string, MonsterDropTableConfig> dropTablesById) {
        ArgumentNullException.ThrowIfNull(monstersById);
        ArgumentNullException.ThrowIfNull(dropTablesById);

        var resolved = new Dictionary<int, MonsterDropEntryConfig[]>();
        foreach (var kv in monstersById) {
            var monster = kv.Value;
            if (monster.Drops is { Length: > 0 } inline) {
                resolved[monster.Id] = inline;
                continue;
            }

            if (!string.IsNullOrWhiteSpace(monster.DropTable) &&
                dropTablesById.TryGetValue(monster.DropTable.Trim(), out var table)) {
                resolved[monster.Id] = table.Entries;
            }
        }

        return resolved;
    }

    /// <summary>Rejects a drop row that could never be rolled or whose quantity range is inverted or out of bounds.</summary>
    private static void ValidateDropEntries(string context, MonsterDropEntryConfig[]? entries) {
        if (entries is null || entries.Length == 0) {
            return;
        }

        for (var index = 0; index < entries.Length; index++) {
            var entry = entries[index];
            if (entry.ItemId < 0) {
                throw new InvalidOperationException($"{context}[{index}] has negative itemId ({entry.ItemId}).");
            }

            if (!double.IsFinite(entry.Chance) || entry.Chance < 0 || entry.Chance > MaxDropChance) {
                throw new InvalidOperationException(
                    $"{context}[{index}] has chance ({entry.Chance:0.####}); expected 0..{MaxDropChance:0.###}.");
            }

            var min = entry.MinQuantity ?? 1;
            var max = entry.MaxQuantity ?? min;
            if (min < 1) {
                throw new InvalidOperationException($"{context}[{index}] has minQuantity ({min}); expected at least 1.");
            }

            if (max < min) {
                throw new InvalidOperationException(
                    $"{context}[{index}] has maxQuantity ({max}) below minQuantity ({min}).");
            }

            if (max > MaxDropQuantity) {
                throw new InvalidOperationException(
                    $"{context}[{index}] has maxQuantity ({max}) above the {MaxDropQuantity} limit.");
            }
        }
    }

    /// <summary>Validates optional <c>movementSpeedModifier</c> / <c>attackSpeedModifier</c> / <c>castSpeedModifier</c> on a spell temporary-effect row.</summary>
    private static void ValidateSpellTimedEffectSpeedModifiers(int spellIndex, int spellId, SpellTimedEffectSpec row) {
        CheckOptionalSpeedModifier(spellIndex, spellId, "movementSpeedModifier", row.MovementSpeedModifier);
        CheckOptionalSpeedModifier(spellIndex, spellId, "attackSpeedModifier", row.AttackSpeedModifier);
        CheckOptionalSpeedModifier(spellIndex, spellId, "castSpeedModifier", row.CastSpeedModifier);
    }

    private static void CheckOptionalSpeedModifier(int spellIndex, int spellId, string jsonName, double? value) {
        if (!value.HasValue) {
            return;
        }

        var v = value.Value;
        if (double.IsNaN(v) || double.IsInfinity(v)) {
            throw new InvalidOperationException(
                $"Spells.json entry at index {spellIndex} (id {spellId}) temporaryEffects has non-finite {jsonName}.");
        }

        if (v < TemporaryEffectSpeedModifierMath.MinModifier || v > TemporaryEffectSpeedModifierMath.MaxModifier) {
            throw new InvalidOperationException(
                $"Spells.json entry at index {spellIndex} (id {spellId}) temporaryEffects {jsonName} ({v}) must be between {TemporaryEffectSpeedModifierMath.MinModifier} and {TemporaryEffectSpeedModifierMath.MaxModifier}.");
        }
    }

    /// <summary>Validates spell entries and builds an id lookup table used by spell casting handlers and server config packets.</summary>
    public static IReadOnlyDictionary<int, SpellConfig> BuildSpellCatalog(SpellConfig[] spells) {
        ArgumentNullException.ThrowIfNull(spells);
        if (spells.Length == 0) {
            return new Dictionary<int, SpellConfig>();
        }

        var idSet = new HashSet<int>();
        for (var i = 0; i < spells.Length; i++) {
            var spell = spells[i];
            if (string.IsNullOrWhiteSpace(spell.Name)) {
                throw new InvalidOperationException($"Spells.json entry at index {i} has an empty name.");
            }
            if (!idSet.Add(spell.Id)) {
                throw new InvalidOperationException($"Duplicate spell id {spell.Id} in Spells.json.");
            }
            if (!spell.DamageType.HasValue) {
                if (spell.TemporaryEffects is not { Length: > 0 } buffRows) {
                    throw new InvalidOperationException(
                        $"Spells.json entry at index {i} (id {spell.Id}) has no damageType and must define temporaryEffects.");
                }
                foreach (var row in buffRows) {
                    ValidateSpellTimedEffectSpeedModifiers(i, spell.Id, row);
                    if (row.Group < 0) {
                        throw new InvalidOperationException(
                            $"Spells.json entry at index {i} (id {spell.Id}) has negative group ({row.Group}).");
                    }
                    if (row.Duration <= 0) {
                        throw new InvalidOperationException(
                            $"Spells.json entry at index {i} (id {spell.Id}) temporary effect must define positive duration (ms).");
                    }
                }
                if (spell.AoeRadius is not null) {
                    throw new InvalidOperationException(
                        $"Spells.json entry at index {i} is a buff spell and must not define aoeRadius.");
                }
            } else if (spell.DamageType != (int)DamageType.RectangleAoe &&
                spell.DamageType != (int)DamageType.ConeAoe &&
                spell.DamageType != (int)DamageType.LinearAoe &&
                spell.DamageType != (int)DamageType.SingleCell &&
                spell.DamageType != (int)DamageType.GroundEffect) {
                throw new InvalidOperationException(
                    $"Spells.json entry at index {i} has damageType ({spell.DamageType}); expected {(int)DamageType.RectangleAoe}, {(int)DamageType.ConeAoe}, {(int)DamageType.LinearAoe}, {(int)DamageType.SingleCell}, or {(int)DamageType.GroundEffect}.");
            }
            if (spell.DamageType.HasValue && spell.TemporaryEffects is not null) {
                foreach (var row in spell.TemporaryEffects) {
                    ValidateSpellTimedEffectSpeedModifiers(i, spell.Id, row);
                    if (row.Type == (int)TemporaryEffectType.Invisibility) {
                        throw new InvalidOperationException(
                            $"Spells.json entry at index {i} (id {spell.Id}) must not define Invisibility in temporaryEffects on a damage spell.");
                    }
                    if (row.Type != (int)TemporaryEffectType.Chill) {
                        throw new InvalidOperationException(
                            $"Spells.json entry at index {i} (id {spell.Id}) has unsupported on-hit temporary effect type {row.Type}.");
                    }
                    if (row.Group < 0) {
                        throw new InvalidOperationException(
                            $"Spells.json entry at index {i} (id {spell.Id}) has negative group ({row.Group}).");
                    }
                    if (row.Duration <= 0) {
                        throw new InvalidOperationException(
                            $"Spells.json entry at index {i} (id {spell.Id}) temporary effect must define positive duration (ms).");
                    }
                }
            }
            if (spell.AoeRadius is int aoeRadius && aoeRadius < 0) {
                throw new InvalidOperationException($"Spells.json entry at index {i} has negative aoeRadius ({aoeRadius}).");
            }
            if (spell.Group is int group && group < 0) {
                throw new InvalidOperationException($"Spells.json entry at index {i} has negative group ({group}).");
            }
            if (spell.ProjectileSpeed is int projectileSpeed && projectileSpeed <= 0) {
                throw new InvalidOperationException($"Spells.json entry at index {i} has non-positive projectileSpeed ({projectileSpeed}).");
            }
            if (spell.ProjectileDistance is int projectileDistance && projectileDistance <= 0) {
                throw new InvalidOperationException($"Spells.json entry at index {i} has non-positive projectileDistance ({projectileDistance}).");
            }
            if (spell.ProjectileDistance is not null && spell.ProjectileSpeed is null) {
                throw new InvalidOperationException(
                    $"Spells.json entry at index {i} defines projectileDistance but does not define projectileSpeed (required for travel-time delay).");
            }
            if (spell.EmissionSteps is int emissionSteps && emissionSteps <= 0) {
                throw new InvalidOperationException($"Spells.json entry at index {i} has non-positive emissionSteps ({emissionSteps}).");
            }
            if (spell.StartRadius is int startRadius && startRadius < 0) {
                throw new InvalidOperationException($"Spells.json entry at index {i} has negative startRadius ({startRadius}).");
            }
            if (spell.EndRadius is int endRadius && endRadius < 0) {
                throw new InvalidOperationException($"Spells.json entry at index {i} has negative endRadius ({endRadius}).");
            }
            if (spell.StartRadius is int startRadiusValue &&
                spell.EndRadius is int endRadiusValue &&
                startRadiusValue > endRadiusValue) {
                throw new InvalidOperationException(
                    $"Spells.json entry at index {i} has startRadius ({startRadiusValue}) greater than endRadius ({endRadiusValue}).");
            }
            if (spell.StartShards is int startShards && startShards < 0) {
                throw new InvalidOperationException($"Spells.json entry at index {i} has negative startShards ({startShards}).");
            }
            if (spell.EndShards is int endShards && endShards < 0) {
                throw new InvalidOperationException($"Spells.json entry at index {i} has negative endShards ({endShards}).");
            }

            if (spell.DamageType == (int)DamageType.ConeAoe) {
                if (spell.ProjectileSpeed is null ||
                    spell.EmissionSteps is null ||
                    spell.StartRadius is null ||
                    spell.EndRadius is null ||
                    spell.StartShards is null ||
                    spell.EndShards is null) {
                    throw new InvalidOperationException(
                        $"Spells.json entry at index {i} uses ConeAoe and must define projectileSpeed, emissionSteps, startRadius, endRadius, startShards, and endShards.");
                }
            }

            if (spell.DamageType == (int)DamageType.LinearAoe) {
                if (spell.Duration is null) {
                    throw new InvalidOperationException(
                        $"Spells.json entry at index {i} uses LinearAoe and must define duration (ms).");
                }
                if (spell.Duration <= 0) {
                    throw new InvalidOperationException($"Spells.json entry at index {i} has non-positive duration ({spell.Duration}).");
                }
            }

            if (spell.DamageType == (int)DamageType.SingleCell) {
                if (spell.AoeRadius is not null) {
                    throw new InvalidOperationException(
                        $"Spells.json entry at index {i} uses SingleCell and must not define aoeRadius.");
                }
                if (spell.Duration is not null) {
                    throw new InvalidOperationException(
                        $"Spells.json entry at index {i} uses SingleCell and must not define duration (not a linear AoE spell).");
                }
            }

            if (spell.DamageType == (int)DamageType.GroundEffect) {
                if (spell.Group is null) {
                    throw new InvalidOperationException(
                        $"Spells.json entry at index {i} uses GroundEffect and must define group.");
                }
                if (spell.Duration is null) {
                    throw new InvalidOperationException(
                        $"Spells.json entry at index {i} uses GroundEffect and must define duration (ms).");
                }
                var duration = spell.Duration.Value;
                if (duration <= 0) {
                    throw new InvalidOperationException($"Spells.json entry at index {i} has non-positive duration ({spell.Duration}).");
                }
                if (spell.TickRate is int tickRate) {
                    if (tickRate <= 0) {
                        throw new InvalidOperationException($"Spells.json entry at index {i} has non-positive tickRate ({spell.TickRate}).");
                    }
                    if (duration % tickRate != 0) {
                        throw new InvalidOperationException(
                            $"Spells.json entry at index {i} uses GroundEffect and must define duration divisible by tickRate.");
                    }
                }
            }

            if (spell.AttackType is int saty &&
                saty != (int)AttackType.NoInterrupt &&
                saty != (int)AttackType.Interrupt &&
                saty != (int)AttackType.Stun &&
                saty != (int)AttackType.Knockback) {
                throw new InvalidOperationException(
                    $"Spells.json entry at index {i} has attackType ({saty}); expected {(int)AttackType.NoInterrupt}, {(int)AttackType.Interrupt}, {(int)AttackType.Stun}, or {(int)AttackType.Knockback}.");
            }
            if (spell.MpCost is int mpCost && (mpCost < 0 || mpCost > MaxSpellMpCost)) {
                throw new InvalidOperationException(
                    $"Spells.json entry at index {i} (id {spell.Id}) has mpCost ({mpCost}); expected 0..{MaxSpellMpCost}.");
            }
        }

        return spells.ToDictionary(spell => spell.Id);
    }

    /// <summary>Validates item entries and builds an id lookup table used for <see cref="Mmorpg.Network.InitialState"/> item directory payloads.</summary>
    public static IReadOnlyDictionary<int, ItemConfig> BuildItemCatalog(ItemConfig[] items) {
        ArgumentNullException.ThrowIfNull(items);
        if (items.Length == 0) {
            return new Dictionary<int, ItemConfig>();
        }

        var idSet = new HashSet<int>();
        for (var i = 0; i < items.Length; i++) {
            var item = items[i];
            if (string.IsNullOrWhiteSpace(item.Name)) {
                throw new InvalidOperationException($"Items.json entry at index {i} has an empty name.");
            }
            if (string.IsNullOrWhiteSpace(item.ItemType)) {
                throw new InvalidOperationException($"Items.json entry at index {i} has an empty itemType.");
            }
            if (!idSet.Add(item.Id)) {
                throw new InvalidOperationException($"Duplicate item id {item.Id} in Items.json.");
            }
            if (item.WeaponType is int wt &&
                wt != (int)ItemWeaponType.Melee &&
                wt != (int)ItemWeaponType.Bow) {
                throw new InvalidOperationException(
                    $"Items.json entry id {item.Id} has weaponType {wt}; expected {(int)ItemWeaponType.Melee} or {(int)ItemWeaponType.Bow}.");
            }
            if (item.Gender is int g && g is not (0 or 1)) {
                throw new InvalidOperationException(
                    $"Items.json entry id {item.Id} has gender {g}; expected 0 (male) or 1 (female).");
            }
            if (item.RestoreHp is int restoreHp && (restoreHp < 0 || restoreHp > MaxItemRestore)) {
                throw new InvalidOperationException(
                    $"Items.json entry id {item.Id} has restoreHp ({restoreHp}); expected 0..{MaxItemRestore}.");
            }
            if (item.RestoreMp is int restoreMp && (restoreMp < 0 || restoreMp > MaxItemRestore)) {
                throw new InvalidOperationException(
                    $"Items.json entry id {item.Id} has restoreMp ({restoreMp}); expected 0..{MaxItemRestore}.");
            }
            if ((item.RestoreHp > 0 || item.RestoreMp > 0) &&
                (!string.Equals(item.ItemType, "misc", StringComparison.Ordinal) || item.Consumable != true)) {
                throw new InvalidOperationException(
                    $"Items.json entry id {item.Id} defines restoreHp/restoreMp but is not a consumable misc item (itemType '{item.ItemType}', consumable {item.Consumable}); only consumables can restore HP or MP.");
            }
        }

        return items.ToDictionary(entry => entry.Id);
    }

    /// <summary>Ensures dwell area entries reference catalog ids and sane counts before worlds are constructed.</summary>
    public static void ValidateGameWorldDwellAreas(GameWorldConfig gw, IReadOnlyDictionary<int, MonsterConfig> monstersById) {
        ArgumentNullException.ThrowIfNull(gw);
        ArgumentNullException.ThrowIfNull(monstersById);
        if (gw.DwellAreas is null || gw.DwellAreas.Length == 0) {
            return;
        }

        for (var i = 0; i < gw.DwellAreas.Length; i++) {
            var d = gw.DwellAreas[i];
            if (d.Count < 1) {
                throw new InvalidOperationException(
                    $"Game world '{gw.Id}' dwellAreas[{i}].count must be at least 1.");
            }
            if (!monstersById.ContainsKey(d.MonsterId)) {
                throw new InvalidOperationException(
                    $"Game world '{gw.Id}' dwellAreas[{i}].monsterId {d.MonsterId} is not defined in Monsters.json.");
            }
        }
    }

    /// <summary>Validates optional <c>npcs</c> entries: catalog id, facing 0–7, and unique grid cells per world.</summary>
    public static void ValidateGameWorldNpcPlacements(GameWorldConfig gw, IReadOnlyDictionary<int, NpcConfig> npcsById) {
        ArgumentNullException.ThrowIfNull(gw);
        ArgumentNullException.ThrowIfNull(npcsById);
        if (gw.Npcs is null || gw.Npcs.Length == 0) {
            return;
        }

        var seen = new HashSet<(int X, int Y)>();
        for (var i = 0; i < gw.Npcs.Length; i++) {
            var p = gw.Npcs[i];
            if (p.Direction < 0 || p.Direction > 7) {
                throw new InvalidOperationException(
                    $"Game world '{gw.Id}' npcs[{i}].direction must be 0–7 (got {p.Direction}).");
            }

            if (!npcsById.ContainsKey(p.NpcId)) {
                throw new InvalidOperationException(
                    $"Game world '{gw.Id}' npcs[{i}].npcId {p.NpcId} is not defined in NPCs.json.");
            }

            if (!seen.Add((p.X, p.Y))) {
                throw new InvalidOperationException(
                    $"Game world '{gw.Id}' has two or more npcs at ({p.X}, {p.Y}).");
            }
        }
    }

    /// <summary>Rejects NPC placements on cells listed in <see cref="GameWorldConfig.TeleportLocs"/> (server-declared teleport sources).</summary>
    public static void ValidateGameWorldNpcNotOnTeleportCells(GameWorldConfig gw) {
        ArgumentNullException.ThrowIfNull(gw);
        if (gw.Npcs is null || gw.Npcs.Length == 0) {
            return;
        }

        if (gw.TeleportLocs is null || gw.TeleportLocs.Length == 0) {
            return;
        }

        var teleportCells = new HashSet<(int X, int Y)>();
        foreach (var tl in gw.TeleportLocs) {
            foreach (var loc in tl.Locs) {
                teleportCells.Add((loc.X, loc.Y));
            }
        }

        for (var i = 0; i < gw.Npcs.Length; i++) {
            var p = gw.Npcs[i];
            if (teleportCells.Contains((p.X, p.Y))) {
                throw new InvalidOperationException(
                    $"Game world '{gw.Id}' npcs[{i}] at ({p.X}, {p.Y}) conflicts with a teleport source cell.");
            }
        }
    }

    /// <summary>Ensures each configured NPC lies within the loaded map dimensions.</summary>
    public static void ValidateGameWorldNpcBounds(GameWorldConfig gw, GameWorldOccupancyTracker tracker) {
        ArgumentNullException.ThrowIfNull(gw);
        ArgumentNullException.ThrowIfNull(tracker);
        if (gw.Npcs is null || gw.Npcs.Length == 0) {
            return;
        }

        var maxX = tracker.SizeX - 1;
        var maxY = tracker.SizeY - 1;
        for (var i = 0; i < gw.Npcs.Length; i++) {
            var p = gw.Npcs[i];
            if (p.X < 0 || p.X > maxX || p.Y < 0 || p.Y > maxY) {
                throw new InvalidOperationException(
                    $"Game world '{gw.Id}' npcs[{i}] at ({p.X}, {p.Y}) is outside map bounds 0..{maxX} x 0..{maxY}.");
            }
        }
    }

    public static async Task<SettingsConfig> LoadSettings() {
        var settings = await LoadJsonAsync<SettingsConfig>("Settings.json", "settings");
        if (settings.Port is < 1 or > 65535) {
            throw new ArgumentOutOfRangeException(nameof(settings.Port), "Port must be between 1 and 65535 inclusive.");
        }
        if (settings.LogoutTime < 0) {
            throw new ArgumentOutOfRangeException(nameof(settings.LogoutTime), "Logout time must be zero or greater.");
        }
        ArgumentNullException.ThrowIfNull(settings.Threads);
        var th = settings.Threads;
        if (th.GameWorldWorkers < 1) {
            throw new ArgumentOutOfRangeException(nameof(th.GameWorldWorkers), "Game world workers must be at least 1.");
        }
        if (th.GlobalWorldWorkerThread is int globalWorldWorkerThread && globalWorldWorkerThread < 0) {
            throw new ArgumentOutOfRangeException(nameof(th.GlobalWorldWorkerThread), "Global world worker thread must be zero or greater when set.");
        }
        if (settings.ChatMessageMaxLength <= 0) {
            throw new ArgumentOutOfRangeException(nameof(settings.ChatMessageMaxLength), "Chat message max length must be greater than zero.");
        }
        ArgumentNullException.ThrowIfNull(settings.GameWorld);
        var gwHost = settings.GameWorld;
        if (gwHost.TickInterval <= 0) {
            throw new ArgumentOutOfRangeException(nameof(gwHost.TickInterval), "Game world tick interval must be greater than zero.");
        }
        if (gwHost.IncomingMessagesQueueSize <= 0) {
            throw new ArgumentOutOfRangeException(nameof(gwHost.IncomingMessagesQueueSize), "Game world incoming messages queue size must be greater than zero.");
        }
        if (gwHost.IncomingMessagesBatchSizePerDispatch <= 0) {
            throw new ArgumentOutOfRangeException(nameof(gwHost.IncomingMessagesBatchSizePerDispatch), "Game world incoming messages batch size per dispatch must be greater than zero.");
        }
        if (settings.MaxCellsJumpDistance < 0) {
            throw new ArgumentOutOfRangeException(nameof(settings.MaxCellsJumpDistance), "Max cells jump distance must be zero or greater.");
        }
        if (settings.MaxConsecutiveOutboundSendFailures < 0) {
            throw new ArgumentOutOfRangeException(
                nameof(settings.MaxConsecutiveOutboundSendFailures),
                "Max consecutive outbound send failures must be zero or greater (zero disables the circuit breaker).");
        }
        ArgumentNullException.ThrowIfNull(settings.Radius);
        var rad = settings.Radius;
        if (rad.ViewRadiusX < 0) {
            throw new ArgumentOutOfRangeException(nameof(rad.ViewRadiusX), "View radius X must be zero or greater.");
        }
        if (rad.ViewRadiusY < 0) {
            throw new ArgumentOutOfRangeException(nameof(rad.ViewRadiusY), "View radius Y must be zero or greater.");
        }
        if (rad.CameraRadiusX < 0) {
            throw new ArgumentOutOfRangeException(nameof(rad.CameraRadiusX), "Camera radius X must be zero or greater.");
        }
        if (rad.CameraRadiusY < 0) {
            throw new ArgumentOutOfRangeException(nameof(rad.CameraRadiusY), "Camera radius Y must be zero or greater.");
        }
        ArgumentNullException.ThrowIfNull(settings.Ping);
        var ping = settings.Ping;
        if (ping.VarianceSampleSize <= 0) {
            throw new ArgumentOutOfRangeException(nameof(ping.VarianceSampleSize), "Ping variance sample size must be greater than zero.");
        }
        if (ping.AllowedVariance < 0) {
            throw new ArgumentOutOfRangeException(nameof(ping.AllowedVariance), "Ping allowed variance must be zero or greater.");
        }
        if (ping.Timeout <= 0) {
            throw new ArgumentOutOfRangeException(nameof(ping.Timeout), "Ping timeout must be greater than zero.");
        }
        ArgumentNullException.ThrowIfNull(settings.Timings);
        var tm = settings.Timings;
        if (tm.DisconnectTime <= 0) {
            throw new ArgumentOutOfRangeException(nameof(tm.DisconnectTime), "Disconnect time must be greater than zero.");
        }
        if (tm.SpawnProtectionTime < 0) {
            throw new ArgumentOutOfRangeException(nameof(tm.SpawnProtectionTime), "Spawn protection time must be zero or greater.");
        }
        if (tm.KnockbackTimeMs <= 0) {
            throw new ArgumentOutOfRangeException(nameof(tm.KnockbackTimeMs), "Knockback time must be greater than zero.");
        }
        var vc = settings.MovementSpeedViolationsChecker;
        if (vc.Limit <= 0) {
            throw new ArgumentOutOfRangeException(nameof(vc.Limit), "Movement speed violation limit must be greater than zero.");
        }
        if (vc.Window <= 0) {
            throw new ArgumentOutOfRangeException(nameof(vc.Window), "Movement speed violation window must be greater than zero.");
        }
        if (vc.SegmentsPerWindow <= 0) {
            throw new ArgumentOutOfRangeException(nameof(vc.SegmentsPerWindow), "Movement speed violation segments per window must be greater than zero.");
        }
        if (vc.ParalysisDuration < 0) {
            throw new ArgumentOutOfRangeException(nameof(vc.ParalysisDuration), "Paralysis duration must be zero or greater.");
        }
        if (vc.MaxPingVariance < 0) {
            throw new ArgumentOutOfRangeException(nameof(vc.MaxPingVariance), "Max ping variance must be zero or greater.");
        }
        ArgumentNullException.ThrowIfNull(settings.Debug);
        ArgumentNullException.ThrowIfNull(settings.MonsterDefaults);
        var md = settings.MonsterDefaults;
        if (md.ChaseDistance < 0) {
            throw new ArgumentOutOfRangeException(nameof(md.ChaseDistance), "Default monster chase distance must be zero or greater.");
        }
        if (md.ChaseMaxDistance is int dmm && dmm < 0) {
            throw new ArgumentOutOfRangeException(nameof(md.ChaseMaxDistance), "Default monster chase max distance must be zero or greater when set.");
        }
        if (md.AttackSpeed <= 0) {
            throw new ArgumentOutOfRangeException(nameof(md.AttackSpeed), "Default monster attack speed must be greater than zero.");
        }
        if (md.AttackDamageMin > md.AttackDamageMax) {
            throw new ArgumentOutOfRangeException(
                nameof(md.AttackDamageMin),
                "Default monster attack damage min must not exceed default monster attack damage max.");
        }
        if (md.AttackRecoveryTime < 0) {
            throw new ArgumentOutOfRangeException(nameof(md.AttackRecoveryTime), "Default monster attack recovery time must be zero or greater.");
        }
        if (md.MinIdleTime < 0) {
            throw new ArgumentOutOfRangeException(nameof(md.MinIdleTime), "Default monster min idle time must be zero or greater.");
        }
        if (md.MaxIdleTime < 0) {
            throw new ArgumentOutOfRangeException(nameof(md.MaxIdleTime), "Default monster max idle time must be zero or greater.");
        }
        if (md.MinIdleTime > md.MaxIdleTime) {
            throw new ArgumentOutOfRangeException(
                nameof(md.MinIdleTime),
                "Default monster min idle time must not exceed default monster max idle time.");
        }
        if (tm.ArrowSpeed <= 0) {
            throw new ArgumentOutOfRangeException(nameof(tm.ArrowSpeed), "Arrow speed must be greater than zero.");
        }
        if (md.Hp <= 0) {
            throw new ArgumentOutOfRangeException(nameof(md.Hp), "Default monster HP must be greater than zero.");
        }
        if (md.CorpseDecayTime <= 0) {
            throw new ArgumentOutOfRangeException(nameof(md.CorpseDecayTime), "Default monster corpse decay time must be greater than zero.");
        }
        if (md.RespawnTime <= 0) {
            throw new ArgumentOutOfRangeException(nameof(md.RespawnTime), "Default monster respawn time must be greater than zero.");
        }
        if (md.Exp < 0) {
            throw new ArgumentOutOfRangeException(nameof(md.Exp), "Default monster experience must be zero or greater.");
        }
        if (!double.IsFinite(md.DropRate) || md.DropRate < 0 || md.DropRate > MaxMonsterDropRate) {
            throw new ArgumentOutOfRangeException(
                nameof(md.DropRate),
                $"Default monster drop rate ({md.DropRate:0.##}) must be between 0 and {MaxMonsterDropRate:0.##}.");
        }
        if (settings.Leveling is { } leveling) {
            if (leveling.MaxLevel < 1) {
                throw new ArgumentOutOfRangeException(nameof(leveling.MaxLevel), "Leveling max level must be at least 1.");
            }
            if (!double.IsFinite(leveling.ExpRate) || leveling.ExpRate <= 0) {
                throw new ArgumentOutOfRangeException(nameof(leveling.ExpRate), "Leveling experience rate must be a positive number.");
            }
        }
        if (tm.PlayerPickupAnimationTime <= 0) {
            throw new ArgumentOutOfRangeException(nameof(tm.PlayerPickupAnimationTime), "Player pickup animation time must be greater than zero.");
        }
        if (tm.PlayerBowAnimationTime <= 0) {
            throw new ArgumentOutOfRangeException(nameof(tm.PlayerBowAnimationTime), "Player bow animation time must be greater than zero.");
        }
        if (settings.MaxDroppedItemsInStack <= 0) {
            throw new ArgumentOutOfRangeException(nameof(settings.MaxDroppedItemsInStack), "Max dropped items in stack must be greater than zero.");
        }
        if (tm.BlizzardSpellDamageDelayMs < 0) {
            throw new ArgumentOutOfRangeException(nameof(tm.BlizzardSpellDamageDelayMs), "Blizzard spell damage delay must be zero or greater.");
        }
        if (tm.AntiHackTimingLagFactor < 0 || tm.AntiHackTimingLagFactor > 1) {
            throw new ArgumentOutOfRangeException(nameof(tm.AntiHackTimingLagFactor), "Anti-hack timing lag factor must be between zero and one inclusive.");
        }
        ValidateAdminConfig(settings.Admin);
        ValidateAuthConfig(settings.Auth);
        ValidateInventoryConfig(settings.Inventory);
        ValidateAutoSaveConfig(settings.AutoSave);
        ValidateManaRegenConfig(settings.ManaRegen);
        return settings;
    }

    /// <summary>Verifies the optional <c>inventory</c> section holds usable capacity and pickup-range values.</summary>
    private static void ValidateInventoryConfig(InventoryConfig? inventory) {
        if (inventory is null) {
            return;
        }

        if (inventory.MaxBagSlots < 1) {
            throw new InvalidOperationException($"inventory.maxBagSlots ({inventory.MaxBagSlots}) must be at least 1.");
        }

        if (inventory.MaxStackQuantity < 1) {
            throw new InvalidOperationException($"inventory.maxStackQuantity ({inventory.MaxStackQuantity}) must be at least 1.");
        }

        var maxQuantity = Math.Max(Config.MaxDropQuantity, 1);
        if (inventory.MaxStackQuantity < maxQuantity) {
            throw new InvalidOperationException(
                $"inventory.maxStackQuantity ({inventory.MaxStackQuantity}) must be at least the drop quantity limit ({maxQuantity}).");
        }

        if (inventory.PickupRangeCells < 0 || inventory.PickupRangeCells > Config.MaxPickupRangeCells) {
            throw new InvalidOperationException(
                $"inventory.pickupRangeCells ({inventory.PickupRangeCells}) must be between 0 and {Config.MaxPickupRangeCells}.");
        }
    }

    /// <summary>Verifies the optional <c>auth</c> section holds a usable database path and password floor.</summary>
    private static void ValidateAuthConfig(AuthConfig? auth) {
        if (auth is null) {
            return;
        }

        var databasePath = auth.ResolveDatabasePath();
        if (databasePath.Length == 0 || databasePath.IndexOfAny(Path.GetInvalidPathChars()) >= 0) {
            throw new InvalidOperationException($"auth.databasePath '{auth.DatabasePath}' is not a usable file path.");
        }

        if (auth.PasswordMinLength < Server.Auth.AccountRules.MinPasswordLength ||
            auth.PasswordMinLength > Server.Auth.AccountRules.MaxPasswordLength) {
            throw new InvalidOperationException(
                $"auth.passwordMinLength ({auth.PasswordMinLength}) must be between " +
                $"{Server.Auth.AccountRules.MinPasswordLength} and {Server.Auth.AccountRules.MaxPasswordLength}.");
        }

        if (auth.TicketLifetimeSeconds < AuthConfig.MinTicketLifetimeSeconds ||
            auth.TicketLifetimeSeconds > AuthConfig.MaxTicketLifetimeSeconds) {
            throw new InvalidOperationException(
                $"auth.ticketLifetimeSeconds ({auth.TicketLifetimeSeconds}) must be between " +
                $"{AuthConfig.MinTicketLifetimeSeconds} and {AuthConfig.MaxTicketLifetimeSeconds}.");
        }

        foreach (var entry in auth.ResolveTrustedProxies()) {
            if (!Server.Auth.TrustedProxyNetwork.TryParse(entry, out _, out var proxyError)) {
                throw new InvalidOperationException($"auth.trustedProxies: {proxyError}");
            }
        }

        try {
            // Validated here so a typo stops the server instead of silently opening or closing the socket to everyone.
            Server.Security.WebSocketOriginPolicy.Create(auth.ResolveAllowedOrigins());
        } catch (FormatException ex) {
            throw new InvalidOperationException($"auth.allowedOrigins: {ex.Message}", ex);
        }

        if (auth.LoginRateLimit is { } limit) {
            if (limit.IpMaxRequests < AuthLoginRateLimitConfig.MinIpMaxRequests || limit.IpMaxRequests > AuthLoginRateLimitConfig.MaxIpMaxRequests) {
                throw new InvalidOperationException(
                    $"auth.loginRateLimit.ipMaxRequests ({limit.IpMaxRequests}) must be between " +
                    $"{AuthLoginRateLimitConfig.MinIpMaxRequests} and {AuthLoginRateLimitConfig.MaxIpMaxRequests}.");
            }

            if (limit.IpWindowSeconds < AuthLoginRateLimitConfig.MinIpWindowSeconds || limit.IpWindowSeconds > AuthLoginRateLimitConfig.MaxIpWindowSeconds) {
                throw new InvalidOperationException(
                    $"auth.loginRateLimit.ipWindowSeconds ({limit.IpWindowSeconds}) must be between " +
                    $"{AuthLoginRateLimitConfig.MinIpWindowSeconds} and {AuthLoginRateLimitConfig.MaxIpWindowSeconds}.");
            }

            if (limit.AccountMaxFailures < AuthLoginRateLimitConfig.MinAccountMaxFailures || limit.AccountMaxFailures > AuthLoginRateLimitConfig.MaxAccountMaxFailures) {
                throw new InvalidOperationException(
                    $"auth.loginRateLimit.accountMaxFailures ({limit.AccountMaxFailures}) must be between " +
                    $"{AuthLoginRateLimitConfig.MinAccountMaxFailures} and {AuthLoginRateLimitConfig.MaxAccountMaxFailures}.");
            }

            if (limit.AccountLockSeconds < AuthLoginRateLimitConfig.MinAccountLockSeconds || limit.AccountLockSeconds > AuthLoginRateLimitConfig.MaxAccountLockSeconds) {
                throw new InvalidOperationException(
                    $"auth.loginRateLimit.accountLockSeconds ({limit.AccountLockSeconds}) must be between " +
                    $"{AuthLoginRateLimitConfig.MinAccountLockSeconds} and {AuthLoginRateLimitConfig.MaxAccountLockSeconds}.");
            }
        }
    }

    /// <summary>Verifies the optional <c>autoSave</c> section (Phase 2-4) holds usable timings and retry limits.</summary>
    private static void ValidateAutoSaveConfig(AutoSaveConfig? autoSave) {
        if (autoSave is null) {
            return;
        }

        if (autoSave.IntervalSeconds < 1 || autoSave.IntervalSeconds > MaxAutoSaveIntervalSeconds) {
            throw new ArgumentOutOfRangeException(
                nameof(autoSave.IntervalSeconds),
                $"autoSave.intervalSeconds ({autoSave.IntervalSeconds}) must be between 1 and {MaxAutoSaveIntervalSeconds}.");
        }

        if (autoSave.EventDebounceMs < 0 || autoSave.EventDebounceMs > autoSave.IntervalSeconds * 1000) {
            throw new ArgumentOutOfRangeException(
                nameof(autoSave.EventDebounceMs),
                $"autoSave.eventDebounceMs ({autoSave.EventDebounceMs}) must be between 0 and intervalSeconds*1000 ({autoSave.IntervalSeconds * 1000}).");
        }

        if (autoSave.EventMaxDelayMs < autoSave.EventDebounceMs) {
            throw new ArgumentOutOfRangeException(
                nameof(autoSave.EventMaxDelayMs),
                $"autoSave.eventMaxDelayMs ({autoSave.EventMaxDelayMs}) must be at least eventDebounceMs ({autoSave.EventDebounceMs}).");
        }

        if (autoSave.TickIntervalMs < 50 || autoSave.TickIntervalMs > 60_000) {
            throw new ArgumentOutOfRangeException(
                nameof(autoSave.TickIntervalMs),
                $"autoSave.tickIntervalMs ({autoSave.TickIntervalMs}) must be between 50 and 60000.");
        }

        if (autoSave.MaxRetries < 0 || autoSave.MaxRetries > 20) {
            throw new ArgumentOutOfRangeException(nameof(autoSave.MaxRetries), $"autoSave.maxRetries ({autoSave.MaxRetries}) must be between 0 and 20.");
        }

        if (autoSave.RetryBaseDelayMs < 10 || autoSave.RetryMaxDelayMs < autoSave.RetryBaseDelayMs) {
            throw new ArgumentOutOfRangeException(
                nameof(autoSave.RetryBaseDelayMs),
                $"autoSave.retryBaseDelayMs ({autoSave.RetryBaseDelayMs}) must be at least 10 and no greater than retryMaxDelayMs ({autoSave.RetryMaxDelayMs}).");
        }
    }

    /// <summary>Verifies the optional <c>manaRegen</c> section (Phase 2-4) holds usable timings and a sane percentage.</summary>
    private static void ValidateManaRegenConfig(ManaRegenConfig? manaRegen) {
        if (manaRegen is null) {
            return;
        }

        if (!double.IsFinite(manaRegen.OutOfCombatDelaySeconds) || manaRegen.OutOfCombatDelaySeconds < 0 || manaRegen.OutOfCombatDelaySeconds > 600) {
            throw new ArgumentOutOfRangeException(
                nameof(manaRegen.OutOfCombatDelaySeconds),
                $"manaRegen.outOfCombatDelaySeconds ({manaRegen.OutOfCombatDelaySeconds}) must be between 0 and 600.");
        }

        if (!double.IsFinite(manaRegen.MaxMpPercentPerSecond) || manaRegen.MaxMpPercentPerSecond < 0 || manaRegen.MaxMpPercentPerSecond > 100) {
            throw new ArgumentOutOfRangeException(
                nameof(manaRegen.MaxMpPercentPerSecond),
                $"manaRegen.maxMpPercentPerSecond ({manaRegen.MaxMpPercentPerSecond}) must be between 0 and 100.");
        }

        if (manaRegen.TickIntervalMs < 100 || manaRegen.TickIntervalMs > 60_000) {
            throw new ArgumentOutOfRangeException(
                nameof(manaRegen.TickIntervalMs),
                $"manaRegen.tickIntervalMs ({manaRegen.TickIntervalMs}) must be between 100 and 60000.");
        }
    }

    /// <summary>Verifies <c>admin.gmNetworkIds</c> holds only non-empty, unique network ids.</summary>
    private static void ValidateAdminConfig(AdminConfig? admin) {
        if (admin?.GmNetworkIds is not { Length: > 0 } gmNetworkIds) {
            return;
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var gmNetworkId in gmNetworkIds) {
            if (string.IsNullOrWhiteSpace(gmNetworkId)) {
                throw new InvalidOperationException("admin.gmNetworkIds entries must be non-empty strings.");
            }

            if (!seen.Add(gmNetworkId.Trim())) {
                throw new InvalidOperationException($"admin.gmNetworkIds contains duplicate entry '{gmNetworkId.Trim()}'.");
            }
        }
    }
}

/// <summary>Single world-grid coordinate used in config-defined teleports.</summary>
public record WorldLocationConfig(int X, int Y);

/// <summary>Teleport destination world id plus preferred spawn cell in that world.</summary>
public record GameWorldTeleportTargetConfig(string WorldId, WorldLocationConfig Loc);

/// <summary>Config-defined mapping from one or more source cells to a destination world/cell.</summary>
public record GameWorldTeleportConfig(WorldLocationConfig[] Locs, GameWorldTeleportTargetConfig Target);

/// <summary>Resolved teleport destination with the target world's map asset name for client preloading.</summary>
public record GameWorldTeleportTarget(string WorldId, string MapName, WorldLocationConfig Loc);

/// <summary>Resolved teleport set for one world: many source cells that share one target destination.</summary>
public record GameWorldTeleportSet(WorldLocationConfig[] Locs, GameWorldTeleportTarget Target);

/// <summary>Server-authoritative NPC catalog entry for summon UI and validation; client maps <c>id</c> to sprite locally.</summary>
public record NpcConfig(int Id, string Name);

/// <summary>Optional spell cast entry for <see cref="MonsterConfig.Spells"/>: <c>spellId</c> matches <c>Spells.json</c>; <c>castProbability</c> is an independent roll each AI tick (0–1).</summary>
public record MonsterSpellEntry(int SpellId, double CastProbability);

/// <summary>Server-authoritative monster catalog entry: stable id for world dwell config, display name, client sprite id, default step duration in ms (0 = no movement; melee when a player is in range still applies), optional chase distance in Chebyshev cells (default at spawn when omitted), optional max chase follow distance in cells, optional melee attack range in cells (default 1 when omitted), optional attack animation duration in ms, optional damage roll bounds (defaults from settings when omitted), optional post-hit AI idle gate extension in ms (defaults from settings when omitted), optional wander rest duration bounds in ms (defaults from settings when omitted), optional hit mode (<see cref="AttackType"/>, default <see cref="AttackType.NoInterrupt"/>), optional auto-aggro allegiance (<see cref="MonsterAllegiance"/>, default <see cref="MonsterAllegiance.Hostile"/>), optional player stunlock duration in ms after a <see cref="AttackType.Stun"/> hit only (ignored for <see cref="AttackType.Interrupt"/>; default 100 when omitted; JSON <c>attackStunDuration</c>), optional ranged attacks (JSON <c>rangedAttack</c>) using <c>arrowSpeed</c> for damage delay, optional <see cref="Spells"/> for AI spell casts.</summary>
public record MonsterConfig(
    int Id,
    string Name,
    string Sprite,
    int MovementSpeed,
    int? ChaseDistance = null,
    int? ChaseMaxDistance = null,
    int? AttackRange = null,
    int? AttackSpeed = null,
    int? AttackDamageMin = null,
    int? AttackDamageMax = null,
    int? AttackRecoveryTime = null,
    int? MinIdleTime = null,
    int? MaxIdleTime = null,
    int? AttackType = null,
    int? Allegiance = null,
    int? AttackStunDuration = null,
    /// <summary>When true, damage to players uses arrow travel delay after half swing (see <c>arrowSpeed</c> in settings); clients show arrow VFX from <see cref="Mmorpg.Network.MonsterAttacked"/>.</summary>
    bool? RangedAttack = null,
    /// <summary>Max HP when omitted; uses <c>monsterDefaults.hp</c> in <c>Settings.json</c>.</summary>
    int? Hp = null,
    /// <summary>Corpse linger duration in ms before server removal when omitted; uses <c>monsterDefaults.corpseDecayTime</c> in <c>Settings.json</c>.</summary>
    int? CorpseDecayTime = null,
    /// <summary>Delay in ms before a dwell-spawned monster respawns after corpse removal when omitted; uses <c>monsterDefaults.respawnTime</c> in <c>Settings.json</c>.</summary>
    int? RespawnTime = null,
    /// <summary>Optional AI spell list; each entry references <c>Spells.json</c> by id (ground-effect spells are rejected at startup).</summary>
    MonsterSpellEntry[]? Spells = null,
    /// <summary>Experience granted to the player credited with the kill when omitted; uses <c>monsterDefaults.exp</c> in <c>Settings.json</c>.</summary>
    int? Exp = null,
    /// <summary>
    /// Inline drop rows for this monster (JSON <c>drops</c>), each with an item id, a 0–1 chance and an optional quantity
    /// range. Use this <em>or</em> <see cref="DropTable"/>, not both.
    /// </summary>
    MonsterDropEntryConfig[]? Drops = null,
    /// <summary>
    /// Id of a shared table in <c>DropTables.json</c> (JSON <c>dropTable</c>). Grouping monsters into tables is how the
    /// potion tiers are tuned once per tier instead of once per monster.
    /// </summary>
    string? DropTable = null);

/// <summary>
/// One row of a monster drop table (Phase 2-3): <c>itemId</c> is a catalog id from <c>Items.json</c>, <c>chance</c> is an
/// independent 0–1 roll per kill, and <c>minQuantity</c>/<c>maxQuantity</c> bracket the stack size handed out when the row
/// hits (both default to 1).
/// </summary>
public record MonsterDropEntryConfig(int ItemId, double Chance, int? MinQuantity = null, int? MaxQuantity = null);

/// <summary>Named set of drop rows from <c>Config/DropTables.json</c>, referenced by <see cref="MonsterConfig.DropTable"/>.</summary>
public record MonsterDropTableConfig(string Id, MonsterDropEntryConfig[] Entries);

/// <summary>Ranged vs melee for catalog <c>weaponType</c> (JSON and <see cref="Mmorpg.Network.ItemDirectoryEntry"/>).</summary>
public enum ItemWeaponType {
    Melee = 0,
    Bow = 1,
}

/// <summary>One effect row in <c>Items.json</c>; <c>effect</c> matches the client ItemEffect index (0 = STORM_BRINGER … 5 = TINT_APPEARANCE).</summary>
public record ItemEffectConfig(int Effect, int? EffectColor = null);

/// <summary>Server-authoritative item row from <c>Items.json</c> (stable id matches the client sprite registry).</summary>
public record ItemConfig(
    int Id,
    string Name,
    string ItemType,
    string[]? BlockedItemSlots = null,
    bool? Stackable = null,
    bool? Consumable = null,
    ItemEffectConfig[]? Effects = null,
    /// <summary>0 = melee, 1 = bow; omit from JSON for melee.</summary>
    int? WeaponType = null,
    /// <summary>When set, only this gender may equip the item; 0 = male, 1 = female (matches <see cref="Mmorpg.Network.PlayerGender"/>).</summary>
    int? Gender = null,
    /// <summary>
    /// HP restored when the item is consumed (Phase 2-2); JSON <c>restoreHp</c>. The server clamps the result at max HP, so
    /// an item never over-heals. Omitted for items that restore nothing.
    /// </summary>
    int? RestoreHp = null,
    /// <summary>MP restored when the item is consumed (Phase 2-2); JSON <c>restoreMp</c>. Clamped at max MP.</summary>
    int? RestoreMp = null);

/// <summary>One timed effect row from <c>Spells.json</c> <c>temporaryEffects</c>; <c>duration</c> is ms. Optional modifiers are additive to 1 for speed: effective duration ms = base / (1 + sum(modifiers)); see <see cref="TemporaryEffectSpeedModifierMath"/>.</summary>
public record SpellTimedEffectSpec(
    int Type,
    int Group,
    int Duration,
    double? MovementSpeedModifier = null,
    double? AttackSpeedModifier = null,
    double? CastSpeedModifier = null);

/// <summary>Server-authoritative spell catalog entry loaded from <c>Spells.json</c>.</summary>
/// <remarks>For <see cref="DamageType.LinearAoe"/>, <c>projectileSpeed</c> is optional (omitted when the server does not need travel-time delay for damage; clients may use it for visuals when set). For <see cref="DamageType.SingleCell"/>, omit <c>aoeRadius</c> and <c>duration</c>; damage resolves immediately on cast. For <see cref="DamageType.GroundEffect"/>, define <c>group</c> and <c>duration</c>; <c>tickRate</c> is optional and, when set, makes the effect deal periodic damage. When <c>tickRate</c> is omitted, the effect is step-on-only until expiry. <c>aoeRadius</c> is optional and expands placement around the target cell. For <see cref="DamageType.RectangleAoe"/> with projectile-delayed damage, when <c>projectileDistance</c> is set, travel time uses that fixed pixel distance instead of caster-to-target distance. Optional <c>attackType</c> matches <see cref="AttackType"/> (default <see cref="AttackType.Interrupt"/> when omitted). <see cref="DamageType.GroundEffect"/> with <see cref="AttackType.Knockback"/> is applied as <see cref="AttackType.Stun"/> using the caster&apos;s <c>attackStunDuration</c>. Buff-only spells omit <c>damageType</c> and use <c>temporaryEffects</c> (Invisibility). Damage spells may list <c>temporaryEffects</c> for on-hit debuffs (e.g. Chill). For <see cref="DamageType.GroundEffect"/>, those debuffs apply each time damage is delivered (each periodic tick or step-on hit), subject to group stacking rules.</remarks>
public record SpellConfig(
    int Id,
    string Name,
    /// <summary>Omitted for buff-only spells (see <c>temporaryEffects</c>).</summary>
    int? DamageType = null,
    /// <summary>How spell damage applies on targets (<see cref="AttackType"/>); default <see cref="AttackType.Interrupt"/> when omitted from JSON.</summary>
    int? AttackType = null,
    int? AoeRadius = null,
    int? Group = null,
    int? TickRate = null,
    int? ProjectileSpeed = null,
    /// <summary>When set with <c>projectileSpeed</c> for rectangle AoE, damage delay uses this pixel distance (same units as <see cref="Server.Helpers.Projectile"/> tile math) instead of caster-to-target distance.</summary>
    int? ProjectileDistance = null,
    int? EmissionSteps = null,
    int? StartRadius = null,
    int? EndRadius = null,
    int? StartShards = null,
    int? EndShards = null,
    /// <summary>Linear AoE: destination linger duration in ms; server applies damage after <c>duration / 2</c> from cast resolution.</summary>
    int? Duration = null,
    /// <summary>When true, clients may send optional aim-assist target ids on <c>SpellCastRequest</c> to snap the cast cell to that entity.</summary>
    bool? AimAssist = null,
    /// <summary>Buff-only and/or on-hit timed effects; JSON <c>temporaryEffects</c>; each <c>duration</c> is ms.</summary>
    SpellTimedEffectSpec[]? TemporaryEffects = null,
    /// <summary>
    /// MP the server spends when the cast resolves; JSON <c>mpCost</c>. This is the single source of a spell's price:
    /// the client is told the number for display only, and the server never reads an MP value from a packet.
    /// </summary>
    int? MpCost = null);

/// <summary>Optional axis-aligned dwell rectangle in map tiles; when omitted, worlds use full map bounds for that dwell entry.</summary>
public record GameWorldDwellAreaBoundsConfig(int X1, int Y1, int X2, int Y2);

/// <summary>Spawn rule: place <see cref="Count"/> instances of the catalog monster inside the area (or whole map).</summary>
public record GameWorldDwellAreaConfig(int MonsterId, int Count, GameWorldDwellAreaBoundsConfig? Area = null);

/// <summary>One catalog NPC placed at world creation; <see cref="Direction"/> is grid facing 0–7 (matches client direction indices).</summary>
public record GameWorldNpcPlacementConfig(int NpcId, int X, int Y, int Direction);

/// <summary>Static definition of one playable world instance (id, display name, map asset, optional fixed worker, optional teleports, optional monster dwell spawns, optional fixed NPC placements).</summary>
public record GameWorldConfig(
    string Id,
    string Name,
    string Map,
    string? Music = null,
    int? WorkerThread = null,
    GameWorldTeleportConfig[]? TeleportLocs = null,
    GameWorldDwellAreaConfig[]? DwellAreas = null,
    GameWorldNpcPlacementConfig[]? Npcs = null);

/// <summary>Admin (GM) session policy; JSON <c>admin</c> in <c>Settings.json</c>.</summary>
/// <remarks>
/// <see cref="GmNetworkIds"/> lists the authenticate <c>networkId</c> values that hold GM authority; an empty or
/// omitted list grants GM authority to nobody. The resolved flag lands on <c>Server.PlayerSession.IsGm</c> and is
/// carried into the world as <c>Server.World.Game.GameWorldPlayer.IsGm</c>, where it gates the admin-only packets
/// listed in <see cref="Server.Admin.GmAccess"/>.
/// </remarks>
public record AdminConfig(
    /// <summary>Stable client identity strings (case-insensitive) allowed to use admin-only packets.</summary>
    string[]? GmNetworkIds = null);

/// <summary>
/// Account store settings; JSON <c>auth</c> in <c>Settings.json</c>.
/// </summary>
/// <remarks>
/// The database path defaults to <c>Data/arcania.dev.db</c> — inside the server directory, and covered by
/// <c>.gitignore</c> exactly like <c>Chars.dev</c>, so development accounts (and any real ones) never land in a commit.
/// A blank path falls back to that default rather than to an empty file name.
/// </remarks>
public record AuthConfig(
    /// <summary>SQLite database file for accounts; relative paths resolve against the server working directory.</summary>
    string DatabasePath = AuthConfig.DefaultDatabasePath,
    /// <summary>Minimum password length enforced on registration; clamped to <see cref="Server.Auth.AccountRules.MinPasswordLength"/>..<see cref="Server.Auth.AccountRules.MaxPasswordLength"/>.</summary>
    int PasswordMinLength = Server.Auth.AccountRules.MinPasswordLength,
    /// <summary>
    /// Lifetime in seconds of a one-time WebSocket login ticket issued by <c>POST /auth/login</c>. Must be between
    /// <see cref="MinTicketLifetimeSeconds"/> and <see cref="MaxTicketLifetimeSeconds"/>; default 60 seconds.
    /// </summary>
    int TicketLifetimeSeconds = AuthConfig.DefaultTicketLifetimeSeconds,
    /// <summary>
    /// Reverse proxies whose <c>X-Forwarded-For</c> header is trusted to name the client address (IPs or CIDR ranges,
    /// e.g. <c>127.0.0.1</c> for a proxy on this host). Empty by default: the socket address is always used and the
    /// header is ignored.
    /// </summary>
    string[]? TrustedProxies = null,
    /// <summary>Login rate limiting and temporary lockout settings; JSON <c>auth.loginRateLimit</c>.</summary>
    AuthLoginRateLimitConfig? LoginRateLimit = null,
    /// <summary>
    /// Browser origins allowed to open the game WebSocket (scheme://host[:port]). Empty disables the Origin check;
    /// JSON <c>auth.allowedOrigins</c>.
    /// </summary>
    string[]? AllowedOrigins = null) {
    /// <summary>Default account database, kept beside <c>Chars.dev</c> and ignored by git.</summary>
    public const string DefaultDatabasePath = "Data/arcania.dev.db";

    /// <summary>Default one-time ticket lifetime in seconds (short: it only has to cover the connect that follows login).</summary>
    public const int DefaultTicketLifetimeSeconds = 60;

    /// <summary>Shortest accepted ticket lifetime, in seconds.</summary>
    public const int MinTicketLifetimeSeconds = 5;

    /// <summary>Longest accepted ticket lifetime, in seconds.</summary>
    public const int MaxTicketLifetimeSeconds = 300;

    /// <summary>Database path to open, falling back to <see cref="DefaultDatabasePath"/> when the setting is blank.</summary>
    public string ResolveDatabasePath() =>
        string.IsNullOrWhiteSpace(DatabasePath) ? DefaultDatabasePath : DatabasePath.Trim();

    /// <summary>Effective ticket lifetime in seconds (out-of-range values clamp to the allowed window).</summary>
    public int ResolveTicketLifetimeSeconds() =>
        Math.Clamp(TicketLifetimeSeconds, MinTicketLifetimeSeconds, MaxTicketLifetimeSeconds);

    /// <summary>Trusted reverse proxy entries (IPs/CIDRs); empty when not configured.</summary>
    public string[] ResolveTrustedProxies() =>
        TrustedProxies?.Where(entry => !string.IsNullOrWhiteSpace(entry)).Select(entry => entry.Trim()).ToArray()
        ?? Array.Empty<string>();

    /// <summary>Origins allowed to open the WebSocket; empty when not configured (check disabled).</summary>
    public string[] ResolveAllowedOrigins() =>
        AllowedOrigins?.Where(entry => !string.IsNullOrWhiteSpace(entry)).Select(entry => entry.Trim()).ToArray()
        ?? Array.Empty<string>();

    /// <summary>Effective login rate-limit policy (defaults when the section is absent, values clamped to valid ranges).</summary>
    public Server.Auth.LoginRateLimitPolicy ResolveLoginRateLimitPolicy() {
        var configured = LoginRateLimit ?? new AuthLoginRateLimitConfig();
        return new Server.Auth.LoginRateLimitPolicy(
            Math.Clamp(configured.IpMaxRequests, AuthLoginRateLimitConfig.MinIpMaxRequests, AuthLoginRateLimitConfig.MaxIpMaxRequests),
            TimeSpan.FromSeconds(Math.Clamp(configured.IpWindowSeconds, AuthLoginRateLimitConfig.MinIpWindowSeconds, AuthLoginRateLimitConfig.MaxIpWindowSeconds)),
            Math.Clamp(configured.AccountMaxFailures, AuthLoginRateLimitConfig.MinAccountMaxFailures, AuthLoginRateLimitConfig.MaxAccountMaxFailures),
            TimeSpan.FromSeconds(Math.Clamp(configured.AccountLockSeconds, AuthLoginRateLimitConfig.MinAccountLockSeconds, AuthLoginRateLimitConfig.MaxAccountLockSeconds)));
    }
}

/// <summary>Login protection settings; JSON <c>auth.loginRateLimit</c> in <c>Settings.json</c>.</summary>
/// <param name="IpMaxRequests">Requests one client address may make per window (successes and failures count alike).</param>
/// <param name="IpWindowSeconds">Window length in seconds for <paramref name="IpMaxRequests"/>.</param>
/// <param name="AccountMaxFailures">Consecutive failed credential checks before the account name is locked.</param>
/// <param name="AccountLockSeconds">How long the lock lasts before the account unlocks automatically.</param>
public record AuthLoginRateLimitConfig(
    int IpMaxRequests = 20,
    int IpWindowSeconds = 60,
    int AccountMaxFailures = 5,
    int AccountLockSeconds = 300) {
    /// <summary>Smallest accepted per-address request limit.</summary>
    public const int MinIpMaxRequests = 1;
    /// <summary>Largest accepted per-address request limit.</summary>
    public const int MaxIpMaxRequests = 100_000;
    /// <summary>Shortest accepted address window, in seconds.</summary>
    public const int MinIpWindowSeconds = 1;
    /// <summary>Longest accepted address window, in seconds.</summary>
    public const int MaxIpWindowSeconds = 86_400;
    /// <summary>Smallest accepted account failure threshold.</summary>
    public const int MinAccountMaxFailures = 1;
    /// <summary>Largest accepted account failure threshold.</summary>
    public const int MaxAccountMaxFailures = 1_000;
    /// <summary>Shortest accepted lockout duration, in seconds.</summary>
    public const int MinAccountLockSeconds = 1;
    /// <summary>Longest accepted lockout duration, in seconds.</summary>
    public const int MaxAccountLockSeconds = 86_400;
}

/// <summary>Thresholds for detecting impossibly fast movement and applying server-side paralysis.</summary>
public record MovementSpeedViolationCheckConfig(bool Verbose, int Limit, int Window, int SegmentsPerWindow, int ParalysisDuration, int MaxPingVariance);

/// <summary>Ping policy from <c>ping</c> in <c>Settings.json</c> (RTT sampling, disconnect thresholds).</summary>
public record PingConfig(int AllowedVariance, int Timeout, int Interval, int VarianceSampleSize);

/// <summary>Tick cadence and per-<see cref="Server.World.Game.GameWorld"/> incoming message channel sizing; JSON <c>gameWorld</c> in <c>Settings.json</c>.</summary>
public record GameWorldRuntimeSettings(int TickInterval, int IncomingMessagesQueueSize, int IncomingMessagesBatchSizePerDispatch);

/// <summary>Developer diagnostics; JSON <c>debug</c> in <c>Settings.json</c>.</summary>
/// <remarks>When <see cref="ProfileMonstersAILoop"/> is true, each game world logs aggregate monster AI loop time about once per second.</remarks>
public record DebugConfig(bool EnableGcLogs, bool ProfileMonstersAILoop);

/// <summary>View and spell-target radii in grid cells; JSON <c>radius</c> in <c>Settings.json</c>.</summary>
/// <remarks><see cref="CameraRadiusX"/> and <see cref="CameraRadiusY"/> bound how far from the caster’s tile a spell cast’s requested target coordinates may be (axis-aligned, same convention as view radii).</remarks>
public record RadiusConfig(int ViewRadiusX, int ViewRadiusY, int CameraRadiusX, int CameraRadiusY);

/// <summary>Session, animation, and anti-cheat timing slack; JSON <c>timings</c> in <c>Settings.json</c>.</summary>
public record TimingsConfig(
    int DisconnectTime,
    int ArrowSpeed,
    int BlizzardSpellDamageDelayMs,
    int PlayerPickupAnimationTime,
    int PlayerBowAnimationTime,
    int SpawnProtectionTime,
    int KnockbackTimeMs,
    double AntiHackTimingLagFactor);

/// <summary>Worker pool layout; JSON <c>threads</c> in <c>Settings.json</c>.</summary>
public record ThreadsConfig(int GameWorldWorkers, int? GlobalWorldWorkerThread);

/// <summary>Defaults under <c>monsterDefaults</c> in <c>Settings.json</c> when <c>Monsters.json</c> omits the corresponding field.</summary>
/// <remarks><see cref="ChaseMaxDistance"/> when <see langword="null"/> (omit from JSON) applies no server-wide max follow default—only catalog <c>chaseMaxDistance</c> and visibility; when set, used when the catalog omits <c>chaseMaxDistance</c>.</remarks>
public record MonsterDefaultsConfig(
    int ChaseDistance = 6,
    int? ChaseMaxDistance = null,
    int AttackSpeed = 600,
    int AttackDamageMin = 1,
    int AttackDamageMax = 5,
    int AttackRecoveryTime = 400,
    int MinIdleTime = 0,
    int MaxIdleTime = 5000,
    int Hp = 100,
    int CorpseDecayTime = 3000,
    int RespawnTime = 3000,
    /// <summary>Experience when <c>Monsters.json</c> omits <c>exp</c>; 0 means "this monster rewards nothing".</summary>
    int Exp = 0,
    /// <summary>
    /// Multiplier applied to every drop row's <c>chance</c> (Phase 2-3; JSON <c>monsterDefaults.dropRate</c>). 1.0 keeps
    /// the designed rates, 0 disables monster drops entirely, and 2.0 doubles them - one knob for an event or a test run.
    /// </summary>
    double DropRate = 1.0);

/// <summary>Character growth tuning (Phase 2-1); JSON <c>leveling</c> in <c>Settings.json</c>.</summary>
/// <remarks><see cref="MaxLevel"/> must match the loaded <c>Levels.json</c> table; <see cref="ExpRate"/> multiplies monster experience (1.0 = designed rate) and exists for development and verification.</remarks>
public record LevelingConfig(int MaxLevel = LevelRules.DefaultMaxLevel, double ExpRate = 1.0);

/// <summary>
/// Bag capacity and ground-pickup rules (Phase 2-3); JSON <c>inventory</c> in <c>Settings.json</c>.
/// </summary>
/// <param name="MaxBagSlots">Most bag entries one character may hold; a pickup that needs a new entry is refused at this count.</param>
/// <param name="MaxStackQuantity">Most units one stackable bag entry may hold; a pickup that only fits by merging into a stack is refused when that stack is already at this count.</param>
/// <param name="PickupRangeCells">Largest Chebyshev cell distance a player may stand from a ground item and still take it (0 = same cell only, 1 = the eight neighbours also count).</param>
public record InventoryConfig(int MaxBagSlots = 100, int MaxStackQuantity = 9_999, int PickupRangeCells = 1);

/// <summary>
/// Automatic character save timings and retry limits (Phase 2-4); JSON <c>autoSave</c> in <c>Settings.json</c>.
/// </summary>
/// <param name="Enabled">When false the periodic/event auto-save loop and dirty notifications do nothing (manual, logout, disconnect and shutdown saves still run).</param>
/// <param name="IntervalSeconds">Longest time a connected character may go without a periodic save.</param>
/// <param name="EventDebounceMs">Quiet time after the last dirty event before an event-triggered save runs; bursts of events coalesce into one save.</param>
/// <param name="EventMaxDelayMs">Upper bound on how long an event-triggered save may be postponed by continuous events.</param>
/// <param name="TickIntervalMs">How often the server auto-save loop checks for due saves.</param>
/// <param name="MaxRetries">Consecutive failed auto-save attempts before giving up until the next event or interval.</param>
/// <param name="RetryBaseDelayMs">First retry delay after a failed auto-save (doubled per consecutive failure).</param>
/// <param name="RetryMaxDelayMs">Cap for the exponential retry delay.</param>
public record AutoSaveConfig(
    bool Enabled = true,
    int IntervalSeconds = 60,
    int EventDebounceMs = 1000,
    int EventMaxDelayMs = 5000,
    int TickIntervalMs = 250,
    int MaxRetries = 5,
    int RetryBaseDelayMs = 1000,
    int RetryMaxDelayMs = 30000);

/// <summary>
/// MP natural regeneration policy (Phase 2-4); JSON <c>manaRegen</c> in <c>Settings.json</c>.
/// </summary>
/// <param name="Enabled">When false MP never regenerates on its own.</param>
/// <param name="OutOfCombatDelaySeconds">Seconds after the last damage dealt or taken before the character counts as out of combat.</param>
/// <param name="MaxMpPercentPerSecond">Maximum MP restored per second while out of combat, as a percentage of max MP (fractional points accumulate).</param>
/// <param name="TickIntervalMs">World regen tick period; elapsed time is measured from the clock so a late tick catches up.</param>
public record ManaRegenConfig(
    bool Enabled = true,
    double OutOfCombatDelaySeconds = 5,
    double MaxMpPercentPerSecond = 1.0,
    int TickIntervalMs = 1000);

/// <summary>Shape of <c>Config/Levels.json</c>: the fixed experience table (Phase 2-1).</summary>
/// <remarks><see cref="ExpToNext"/> holds one row per level from 1 to <see cref="MaxLevel"/>; the last row is 0 because max level has no next level.</remarks>
public record LevelTableConfig(int MaxLevel, int[] ExpToNext);

/// <summary>
/// One purchasable/sellable row of a shop (Phase 3-1); JSON <c>items</c> in <c>Config/Shops.json</c>.
/// </summary>
/// <param name="ItemId">Catalog id from <c>Items.json</c>.</param>
/// <param name="BuyPrice">Adena the player pays for one unit; 0 means the shop does not sell this item.</param>
/// <param name="SellPrice">Adena the shop pays for one unit; 0 means the shop does not buy this item back.</param>
public record ShopItemConfig(int ItemId, long BuyPrice = 0, long SellPrice = 0);

/// <summary>
/// One NPC shop (Phase 3-1); one row of <c>Config/Shops.json</c>.
/// </summary>
/// <param name="Id">Stable shop id used in logs and in <c>ShopOpened</c>.</param>
/// <param name="Name">Display name of the window.</param>
/// <param name="NpcCatalogIds">NPC catalog ids (from <c>NPCs.json</c>) whose placed instances open this shop. A catalog id belongs to at most one shop.</param>
/// <param name="Items">What the shop sells and buys, with the price per unit.</param>
public record ShopConfig(string Id, string Name, int[] NpcCatalogIds, ShopItemConfig[] Items);

/// <summary>Resolved shop catalog: shops by id and the shop each NPC catalog id opens.</summary>
public sealed record ShopCatalog(
    IReadOnlyDictionary<string, ShopConfig> ShopsById,
    IReadOnlyDictionary<int, ShopConfig> ShopsByNpcCatalogId,
    IReadOnlyDictionary<(string ShopId, int ItemId), ShopItemConfig> RowsByShopAndItem) {
    /// <summary>A world with no shops (tests and maps without a merchant).</summary>
    public static ShopCatalog Empty { get; } = new(
        new Dictionary<string, ShopConfig>(StringComparer.Ordinal),
        new Dictionary<int, ShopConfig>(),
        new Dictionary<(string ShopId, int ItemId), ShopItemConfig>());
}

/// <summary>Runtime tuning for networking, visibility, tick rate, spawn, and anti-cheat checks.</summary>
/// <remarks><see cref="Port"/> and <see cref="BindHost"/> form the HTTP listener address (loopback by default, so a dev server is not exposed to the internet). <see cref="CharsDirectory"/> keeps the development character saves apart from any real player data. <see cref="MonsterDefaults"/> (<see cref="MonsterDefaultsConfig"/>) supplies server-wide monster catalog fallbacks. <see cref="MonsterDefaultsConfig.ChaseMaxDistance"/> when <see langword="null"/> applies no max-follow default for omitted catalog <c>chaseMaxDistance</c>. <see cref="Radius"/> (<see cref="RadiusConfig"/>) defines visibility view radii and camera-bounded spell targets.</remarks>
public record SettingsConfig(
    int Port,
    TimingsConfig Timings,
    ThreadsConfig Threads,
    int ChatMessageMaxLength,
    int LogoutTime,
    PingConfig Ping,
    GameWorldRuntimeSettings GameWorld,
    bool CourseCorrection,
    RadiusConfig Radius,
    string InitialMap,
    bool SpawnToRandomMap,
    MovementSpeedViolationCheckConfig MovementSpeedViolationsChecker,
    DebugConfig Debug,
    MonsterDefaultsConfig MonsterDefaults,
    bool SpawnInMiddle = true,
    int MaxCellsJumpDistance = 3,
    /// <summary>Maximum number of dropped bag entries retained on one ground cell; only the newest top entry is visible.</summary>
    int MaxDroppedItemsInStack = 10,
    /// <summary>When true, serialize outbound protobuf with <c>MessageExtensions.WriteTo(Span&lt;byte&gt;)</c> instead of <see cref="System.IO.MemoryStream"/> + <see cref="Google.Protobuf.CodedOutputStream"/>; JSON <c>enableZeroCopyProtobufTransfer</c> in <c>Settings.json</c>. Produces less garbage, but in benchmarks reduces throughput versus the stream path.</summary>
    bool EnableZeroCopyProtobufTransfer = false,
    /// <summary>After this many consecutive outbound encode/send failures (excluding cancellation), cancel the connection receive loop. Zero disables the circuit breaker. JSON <c>maxConsecutiveOutboundSendFailures</c>.</summary>
    int MaxConsecutiveOutboundSendFailures = 10,
    /// <summary>Admin (GM) session policy; JSON <c>admin</c> in <c>Settings.json</c>. Absent means no session holds GM authority.</summary>
    AdminConfig? Admin = null,
    /// <summary>Character growth tuning; JSON <c>leveling</c> in <c>Settings.json</c>. Absent uses the designed defaults (max level 50, rate 1.0).</summary>
    LevelingConfig? Leveling = null,
    /// <summary>
    /// Host the HTTP listener binds to; JSON <c>bindHost</c> in <c>Settings.json</c>. Defaults to <c>127.0.0.1</c> so a dev server is
    /// not reachable from the internet; set it to <c>0.0.0.0</c> only deliberately (e.g. a container or a private LAN test).
    /// </summary>
    string BindHost = "127.0.0.1",
    /// <summary>
    /// Directory (relative to the server working directory, or absolute) holding per-character save JSON; JSON
    /// <c>charactersDirectory</c> in <c>Settings.json</c>. Defaults to <c>Chars.dev</c> so development characters stay apart
    /// from real player saves.
    /// </summary>
    string CharactersDirectory = "Chars.dev",
    /// <summary>
    /// Account store settings; JSON <c>auth</c> in <c>Settings.json</c>. Absent means the development defaults from
    /// <see cref="AuthConfig"/> (<c>Data/arcania.dev.db</c>, 8-character minimum password).
    /// </summary>
    AuthConfig? Auth = null,
    /// <summary>
    /// Bag capacity and ground-pickup rules; JSON <c>inventory</c> in <c>Settings.json</c>. Absent uses
    /// <see cref="InventoryConfig"/> defaults (100 bag entries, 9 999 per stack, pickup from the same or an adjacent cell).
    /// </summary>
    InventoryConfig? Inventory = null,
    /// <summary>Automatic save timings and retry limits (Phase 2-4); JSON <c>autoSave</c>. Absent uses the 60 s interval defaults.</summary>
    AutoSaveConfig? AutoSave = null,
    /// <summary>MP natural regeneration policy (Phase 2-4); JSON <c>manaRegen</c>. Absent uses the 5 s / 1% defaults.</summary>
    ManaRegenConfig? ManaRegen = null) {
    /// <summary>Default listen address: loopback only.</summary>
    public const string LoopbackBindHost = "127.0.0.1";

    /// <summary>Default character save directory for the bundled development server.</summary>
    public const string DefaultCharactersDirectory = "Chars.dev";

    /// <summary>True when the configured listener is reachable only from this machine.</summary>
    public bool BindsToLoopbackOnly => HostIsLoopback(ResolveBindHost());

    /// <summary>True when <paramref name="host"/> names the loopback interface (empty means the framework default).</summary>
    public static bool HostIsLoopback(string? host) {
        var trimmed = host?.Trim();
        if (string.IsNullOrEmpty(trimmed)) {
            return false;
        }

        return string.Equals(trimmed, "localhost", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "127.0.0.1", StringComparison.Ordinal) ||
            string.Equals(trimmed, "::1", StringComparison.Ordinal) ||
            string.Equals(trimmed, "[::1]", StringComparison.Ordinal);
    }

    /// <summary>Character save directory to use, falling back to the default when the setting is blank.</summary>
    public string ResolveCharactersDirectory() {
        return string.IsNullOrWhiteSpace(CharactersDirectory) ? DefaultCharactersDirectory : CharactersDirectory.Trim();
    }

    /// <summary>Bag capacity and pickup rules to enforce, falling back to <see cref="InventoryConfig"/> defaults when <c>inventory</c> is absent.</summary>
    public InventoryConfig ResolveInventory() {
        return Inventory ?? new InventoryConfig();
    }

    /// <summary>Automatic save timings to enforce, falling back to the <see cref="AutoSaveConfig"/> defaults when <c>autoSave</c> is absent.</summary>
    public AutoSaveConfig ResolveAutoSave() {
        return AutoSave ?? new AutoSaveConfig();
    }

    /// <summary>MP natural regeneration policy, falling back to the <see cref="ManaRegenConfig"/> defaults when <c>manaRegen</c> is absent.</summary>
    public ManaRegenConfig ResolveManaRegen() {
        return ManaRegen ?? new ManaRegenConfig();
    }

    /// <summary>Effective multiplier for every monster drop chance, from <c>monsterDefaults.dropRate</c> (1.0 when absent).</summary>
    public double ResolveMonsterDropRate() {
        return MonsterDefaults?.DropRate ?? 1.0;
    }

    /// <summary>Listen address to use, falling back to loopback when the setting is blank.</summary>
    public string ResolveBindHost() {
        return string.IsNullOrWhiteSpace(BindHost) ? LoopbackBindHost : BindHost.Trim();
    }

    /// <summary>Account database path to open, falling back to <see cref="AuthConfig.DefaultDatabasePath"/> when <c>auth</c> is absent.</summary>
    public string ResolveAuthDatabasePath() {
        return (Auth ?? new AuthConfig()).ResolveDatabasePath();
    }

    /// <summary>Minimum password length to enforce, falling back to <see cref="Server.Auth.AccountRules.MinPasswordLength"/> when <c>auth</c> is absent.</summary>
    public int ResolveAuthPasswordMinLength() {
        return (Auth ?? new AuthConfig()).PasswordMinLength;
    }

    /// <summary>One-time WebSocket ticket lifetime in seconds, falling back to 60 when <c>auth</c> is absent.</summary>
    public int ResolveAuthTicketLifetimeSeconds() {
        return (Auth ?? new AuthConfig()).ResolveTicketLifetimeSeconds();
    }

    /// <summary>Trusted reverse proxy entries from <c>auth.trustedProxies</c>; empty when absent.</summary>
    public string[] ResolveAuthTrustedProxies() {
        return (Auth ?? new AuthConfig()).ResolveTrustedProxies();
    }

    /// <summary>Effective login rate-limit policy from <c>auth.loginRateLimit</c>; defaults when absent.</summary>
    public Server.Auth.LoginRateLimitPolicy ResolveAuthLoginRateLimitPolicy() {
        return (Auth ?? new AuthConfig()).ResolveLoginRateLimitPolicy();
    }

    /// <summary>Origins allowed to open the game WebSocket, from <c>auth.allowedOrigins</c>.</summary>
    public string[] ResolveAuthAllowedOrigins() {
        return (Auth ?? new AuthConfig()).ResolveAllowedOrigins();
    }
}
