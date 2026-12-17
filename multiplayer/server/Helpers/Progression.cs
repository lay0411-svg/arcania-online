using Server.Leveling;
using Server.Utils;
using Server.World;
using Server.World.Game;

namespace Server.Helpers;

/// <summary>
/// Server-authoritative character growth: turns a monster kill into experience for the credited player and tells that
/// client what changed. Everything here runs on the world worker thread, so a player's level, experience and HP/MP are
/// only ever changed in one place and in one order.
/// </summary>
public static class Progression {
    /// <summary>
    /// Grants the kill's experience to the player credited with the killing blow.
    /// </summary>
    /// <remarks>
    /// Called from <see cref="MonsterVisibility.BroadcastMonsterDied"/>, the single death fan-out, which runs exactly once
    /// per monster because the underlying hit path only reports the transition to 0 HP. That is what keeps a kill from
    /// paying twice without any extra bookkeeping. Summons carry a reward of 0 and GM kills carry no player credit, so
    /// neither pays out.
    /// </remarks>
    public static void AwardKillExperience(GameWorldRef wr, GameWorldMonster monster) {
        ArgumentNullException.ThrowIfNull(monster);
        if (monster.ExperienceReward <= 0) {
            return;
        }

        if (monster.KillingBlowPlayerId is not long playerId || playerId == 0) {
            return;
        }

        if (!wr.World.TryGetConnectedPlayerById(playerId, out var player)) {
            return;
        }

        var gained = LevelRules.KillExperience(monster.ExperienceReward, wr.Settings.Leveling?.ExpRate ?? 1.0);
        if (gained <= 0) {
            return;
        }

        var reachedLevels = player.AddExperience(gained);

        NetworkManager.SendToPlayer(
            player,
            NetworkManager.CreateExpGained(gained, player.Experience, player.ExperienceToNextLevel));
        foreach (var level in reachedLevels) {
            NetworkManager.SendToPlayer(player, NetworkManager.CreateLevelUp(level));
        }

        // The snapshot is the truth for the HUD: it arrives after every change above, so the client never renders a
        // level, bar or gauge the server did not just confirm.
        NetworkManager.SendToPlayer(player, NetworkManager.CreatePlayerProgress(player));
        NetworkManager.SendToPlayer(
            player,
            NetworkManager.CreateHpUpdated(player.Hp, player.MaxHp, player.Mp, player.MaxMp));
    }
}
