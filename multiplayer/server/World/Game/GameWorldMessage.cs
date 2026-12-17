using Server;
using Mmorpg.Network;

namespace Server.World.Game;

/// <summary>Base type for messages delivered to a single <see cref="GameWorld"/> mailbox.</summary>
public abstract record GameWorldMessage;

/// <summary>Persisted character settings and location captured from a <see cref="GameWorldPlayer"/> for disk saves, login restore, and world transfer handoff.</summary>
public sealed record PersistedInventoryItem(
    int ItemId,
    long ItemUid,
    int? BagX,
    int? BagY,
    int Quantity,
    int BagZIndex,
    ItemEffectConfig[]? EffectOverrides);

/// <summary>Persisted equipped item row keyed by server slot name (for example <c>weapon</c> or <c>ring-left</c>).</summary>
public sealed record PersistedEquippedItem(
    int ItemId,
    long ItemUid,
    int? BagX,
    int? BagY,
    ItemEffectConfig[]? EffectOverrides);

/// <summary>Persisted equipped item row keyed by server slot name (for example <c>weapon</c> or <c>ring-left</c>); omits bag-only runtime fields like quantity and z-order.</summary>
public sealed record PersistedEquippedInventoryItem(
    string Slot,
    PersistedEquippedItem Item);

/// <summary>Persisted character settings and location captured from a <see cref="GameWorldPlayer"/> for disk saves, login restore, and world transfer handoff. Optional <c>FacingDirection</c> is grid facing 0–7; absent in older JSON files.</summary>
public sealed record PlayerPersistenceState(
    string GameWorldId,
    int X,
    int Y,
    int MovementSpeedMs,
    int CastSpeedMs,
    int AttackSpeedMs,
    int AttackRange,
    int Damage,
    int StunDuration,
    int AttackType,
    bool AttackMode,
    bool RunMode,
    bool AllowDashAttack,
    /// <summary>0 = male, 1 = female; matches <see cref="Mmorpg.Network.PlayerGender"/>.</summary>
    int GenderValue = 0,
    /// <summary>0 = light, 1 = tanned, 2 = dark; matches <see cref="Mmorpg.Network.PlayerSkinColor"/>.</summary>
    int SkinColorValue = 0,
    /// <summary>Hair style index 0–7 (client Style 1–8).</summary>
    int HairStyleIndex = 0,
    /// <summary>Underwear palette index 0–7.</summary>
    int UnderwearColorIndex = 0,
    int? FacingDirection = null,
    PersistedInventoryItem[]? BagItems = null,
    PersistedEquippedInventoryItem[]? EquippedItems = null,
    string CharacterName = "",
    /// <summary>Character level (1..max). Absent in saves written before Phase 2-1, which load as level 1.</summary>
    int? Level = null,
    /// <summary>Experience toward the next level; 0 at max level. Absent in saves written before Phase 2-1.</summary>
    int? Exp = null,
    /// <summary>Saved current HP; absent (legacy save) means "spawn at full HP".</summary>
    int? Hp = null,
    /// <summary>Saved current MP; absent (legacy save) means "spawn at full MP".</summary>
    int? Mp = null,
    /// <summary>
    /// Attack override: <c>0</c> (or absent with a legacy <see cref="Damage"/> of 100) means "derive attack from level";
    /// a positive value is a GM-set fixed attack kept for compatibility.
    /// </summary>
    int? DamageOverride = null,
    /// <summary>
    /// Phase 3-1 money held by the character. Absent in saves written before the shop existed, which load as 0 — the
    /// character keeps everything else it had, and nothing is reset.
    /// </summary>
    long? Adena = null);

/// <summary>State carried across worlds during a transfer: session identity plus the player settings snapshot to reapply in the target world.</summary>
public sealed record TransferredPlayerState(Guid SessionId, PlayerPersistenceState State);

/// <summary>Authoritative destination chosen by the source world; spawn coordinates are optional for non-teleport transfers.</summary>
public sealed record WorldTransferDestination(string WorldId, int? SpawnX, int? SpawnY);

/// <summary>First-time join: session id plus outbound hooks installed on the WebSocket connection.</summary>
/// <remarks><see cref="IsGm"/> carries admin authority resolved from <c>Settings.json</c> <c>admin.gmNetworkIds</c> at authentic time.</remarks>
public sealed record PlayerConnectedMessage(
    Guid SessionId,
    Action<ServerMessage> SendMessage,
    Action<string?> RequestDisconnect,
    Action<WorldTransferDestination> RequestWorldChange,
    PlayerPersistenceState? PersistedState,
    string CharacterName,
    /// <summary>Clears pending logout and notifies client when combat damage cancels a timed logout.</summary>
    Action InterruptLogoutDueToCombat,
    /// <summary>True when the authenticated session holds GM authority; defaults to least privilege.</summary>
    bool IsGm = false,
    /// <summary>Phase 2-4: called on the world thread when this player's persisted state becomes dirty (exp, loot, HP/MP, …).</summary>
    Action<Guid>? StateDirtyNotification = null) : GameWorldMessage;

/// <summary>Snapshot of a player's persistent state plus the world's dirty counter at capture time (Phase 2-4 auto-save).</summary>
public sealed record PlayerSaveSnapshot(PlayerPersistenceState State, long Revision);

/// <summary>Ask a world to snapshot a player's state and dirty revision for the auto-save loop in <c>Server.cs</c>.</summary>
public sealed record CapturePlayerSaveSnapshotMessage(
    Guid SessionId,
    TaskCompletionSource<PlayerSaveSnapshot?> Completion) : GameWorldMessage;

/// <summary>Existing in-world player attached a new socket after disconnect grace.</summary>
/// <remarks><see cref="IsGm"/> re-applies the server-resolved session authority so a reconnect cannot keep stale GM rights.</remarks>
public sealed record PlayerReconnectedMessage(
    Guid SessionId,
    Action<ServerMessage> SendMessage,
    Action<string?> RequestDisconnect,
    Action<WorldTransferDestination> RequestWorldChange,
    string CharacterName,
    /// <summary>True when the reattached session holds GM authority; defaults to least privilege.</summary>
    bool IsGm = false) : GameWorldMessage;

/// <summary>Socket closed; <paramref name="SessionRemainsActive"/> controls whether others still see a disconnected ghost in range.</summary>
public sealed record PlayerDisconnectedMessage(Guid SessionId, bool SessionRemainsActive) : GameWorldMessage;

/// <summary>Emitted by cleanup when the reconnect window expired—world should remove the player entity.</summary>
public sealed record RemoveDisconnectedPlayerMessage(Guid SessionId) : GameWorldMessage;

/// <summary>Gameplay packet from an authenticated client already bound to this world.</summary>
public sealed record ClientPacketMessage(Guid SessionId, ClientMessage Message) : GameWorldMessage;

/// <summary>Ask a world to snapshot the current player settings and location for immediate persistence in <c>Server.cs</c>.</summary>
public sealed record SavePlayerStateRequestMessage(
    Guid SessionId,
    TaskCompletionSource<PlayerPersistenceState?> Completion) : GameWorldMessage;

/// <summary>Ask source world to remove the player and signal <see cref="Completion"/> with transfer payload.</summary>
public sealed record TransferPlayerOutMessage(
    Guid SessionId,
    string TargetWorldId,
    TaskCompletionSource<TransferredPlayerState?> Completion) : GameWorldMessage;

/// <summary>Ask target world to spawn the player using preserved state and the same send/disconnect hooks.</summary>
/// <remarks><see cref="IsGm"/> keeps GM authority across a portal/world transfer.</remarks>
public sealed record TransferPlayerInMessage(
    TransferredPlayerState Player,
    int? SpawnX,
    int? SpawnY,
    Action<ServerMessage> SendMessage,
    Action<string?> RequestDisconnect,
    Action<WorldTransferDestination> RequestWorldChange,
    Action InterruptLogoutDueToCombat,
    /// <summary>True when the authenticated session holds GM authority; defaults to least privilege.</summary>
    bool IsGm = false,
    /// <summary>Phase 2-4: called on the world thread when the transferred player's persisted state becomes dirty.</summary>
    Action<Guid>? StateDirtyNotification = null) : GameWorldMessage;
