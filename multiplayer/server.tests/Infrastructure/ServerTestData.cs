using Server.Leveling;
using Server.Utils;
using Server.World.Game;

namespace Server.Tests.Infrastructure;

/// <summary>
/// Shared, immutable server configuration for tests: the real <c>Settings.json</c>, monster/spell/item/NPC catalogs,
/// and a walkable <c>aresden</c> map loaded from <c>Config/maps</c>. Building it once keeps every world fixture cheap
/// and identical, and gives new tests (experience, level-up, stats) the same starting point.
/// </summary>
internal sealed class ServerTestData {
    private ServerTestData(
        SettingsConfig settings,
        IReadOnlyDictionary<string, MonsterConfig> monsterCatalogBySprite,
        IReadOnlyDictionary<int, MonsterConfig> monstersById,
        IReadOnlyDictionary<int, SpellConfig> spellsById,
        IReadOnlyDictionary<int, ItemConfig> itemsById,
        IReadOnlyDictionary<int, NpcConfig> npcsById,
        IReadOnlyDictionary<string, MonsterDropTableConfig> dropTablesById,
        IReadOnlyDictionary<int, MonsterDropEntryConfig[]> monsterDropsByMonsterId,
        ShopCatalog shops) {
        Settings = settings;
        MonsterCatalogBySprite = monsterCatalogBySprite;
        MonstersById = monstersById;
        SpellsById = spellsById;
        ItemsById = itemsById;
        NpcsById = npcsById;
        DropTablesById = dropTablesById;
        MonsterDropsByMonsterId = monsterDropsByMonsterId;
        Shops = shops;
    }

    private static readonly Lazy<ServerTestData> instance = new(Load);

    /// <summary>The process-wide fixture instance.</summary>
    public static ServerTestData Instance => instance.Value;

    public SettingsConfig Settings { get; }
    public IReadOnlyDictionary<string, MonsterConfig> MonsterCatalogBySprite { get; }
    public IReadOnlyDictionary<int, MonsterConfig> MonstersById { get; }
    public IReadOnlyDictionary<int, SpellConfig> SpellsById { get; }
    public IReadOnlyDictionary<int, ItemConfig> ItemsById { get; }
    public IReadOnlyDictionary<int, NpcConfig> NpcsById { get; }

    /// <summary>Phase 2-3 drop tables from the repository <c>Config/DropTables.json</c>.</summary>
    public IReadOnlyDictionary<string, MonsterDropTableConfig> DropTablesById { get; }

    /// <summary>Effective drop rows per catalog monster id, resolved exactly like the server does at startup.</summary>
    public IReadOnlyDictionary<int, MonsterDropEntryConfig[]> MonsterDropsByMonsterId { get; }

    /// <summary>Phase 3-1 shops loaded from the repository <c>Config/Shops.json</c>, validated like the server does at startup.</summary>
    public ShopCatalog Shops { get; }

    /// <summary>Catalog NPC id that opens the general store (the "Shop Keeper" sprite, id 0).</summary>
    public int ShopNpcCatalogId => Shops.ShopsByNpcCatalogId.Keys.OrderBy(id => id).First();

    /// <summary>The single shop the repository ships; every price assertion reads this.</summary>
    public ShopConfig GeneralStore => Shops.ShopsByNpcCatalogId[ShopNpcCatalogId];

    /// <summary>Item ids the general store sells and buys, in id order.</summary>
    public int[] ShopItemIds => GeneralStore.Items.Select(row => row.ItemId).OrderBy(id => id).ToArray();

    /// <summary>Price row for <paramref name="itemId"/> in the general store.</summary>
    public ShopItemConfig ShopRow(int itemId) =>
        GeneralStore.Items.Single(row => row.ItemId == itemId);

    /// <summary>Sprite name of a catalog monster, used by <c>SummonMonsterRequested</c> tests.</summary>
    public string FirstMonsterSprite => MonstersById.Values.OrderBy(m => m.Id).First().Sprite;

    /// <summary>
    /// Item id used by create/equip tests: a weapon that is not part of the starter loadout seeded by
    /// <c>InventoryManager</c> (ids 1, 8, 10, 13, 15, 23), so equipping it is observable as a real change.
    /// </summary>
    public int PlainItemId => ItemsById.Values
        .Where(item => string.Equals(item.ItemType, "weapon", StringComparison.Ordinal) && !StarterLoadoutItemIds.Contains(item.Id))
        .OrderBy(item => item.Id)
        .First()
        .Id;

    /// <summary>Mirror of <c>InventoryManager</c>'s initial equipped item ids; used only to pick test fixtures.</summary>
    private static readonly int[] StarterLoadoutItemIds = { 1, 8, 10, 13, 15, 23 };

    /// <summary>An NPC catalog id, used by <c>SummonNpcRequest</c> tests.</summary>
    public int FirstNpcId => NpcsById.Keys.OrderBy(id => id).First();

    /// <summary>Creates a fresh occupancy tracker for the <c>aresden</c> map (each world needs its own).</summary>
    public GameWorldOccupancyTracker CreateOccupancy(string map = "aresden") =>
        Map.LoadOccupancy(TestRepository.MapsDirectory, map);

    private static ServerTestData Load() {
        var settings = TestRepository.LoadConfig<SettingsConfig>("Settings.json");
        // Phase 2-1: tests run on the packaged experience table, exactly like the server does at startup.
        LevelRules.Configure(LevelTable.FromConfig(TestRepository.LoadConfig<LevelTableConfig>("Levels.json")));
        var monsters = TestRepository.LoadConfig<MonsterConfig[]>("Monsters.json");
        var (bySprite, byId) = Config.BuildMonsterCatalog(monsters);
        var spells = TestRepository.LoadConfig<SpellConfig[]>("Spells.json");
        var items = TestRepository.LoadConfig<ItemConfig[]>("Items.json");
        var npcs = TestRepository.LoadConfig<NpcConfig[]>("NPCs.json");
        var itemsById = Config.BuildItemCatalog(items);
        var dropTables = Config.BuildDropTableCatalog(TestRepository.LoadConfig<MonsterDropTableConfig[]>("DropTables.json"));
        Config.ValidateMonsterDropReferences(byId, dropTables, itemsById);
        return new ServerTestData(
            settings,
            bySprite,
            byId,
            Config.BuildSpellCatalog(spells),
            itemsById,
            Config.BuildNpcCatalog(npcs),
            dropTables,
            Config.ResolveMonsterDrops(byId, dropTables),
            Config.BuildShopCatalog(TestRepository.LoadConfig<ShopConfig[]>("Shops.json"), itemsById, Config.BuildNpcCatalog(npcs)));
    }
}
