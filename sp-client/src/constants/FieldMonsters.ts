import { AttackType } from '../Types';

/**
 * A single default field-monster definition spawned automatically around the player.
 * Sprites are kept to a small, light set (slime / scorpion / orc) so iOS Safari can
 * lazy-load them without stacking many large monster atlases in texture memory.
 */
export interface FieldMonsterTemplate {
    /** Korean display name shown in the monster hover overlay. */
    name: string;
    /** Monster sprite basename matching an entry in `MONSTERS` (e.g. 'slm'). */
    spriteName: string;
    /** Hit points. */
    health: number;
    /** Damage dealt to the player per hit. */
    damage: number;
    /** Movement speed slider value (0-100). */
    movementSpeed: number;
    /** Attack speed slider value (1-100). */
    attackSpeed: number;
    /** Follow distance in cells (monster engages when the player is this close). */
    followDistance: number;
    /** Attack distance in cells. */
    attackDistance: number;
    attackType: AttackType;
}

/** How many default field monsters are kept around at map entry. */
export const FIELD_MONSTER_TARGET_COUNT = 6;

/** Minimum / maximum cell distance from the player where field monsters spawn. */
export const FIELD_MONSTER_MIN_SPAWN_DISTANCE = 5;
export const FIELD_MONSTER_MAX_SPAWN_DISTANCE = 14;

/** Delay range after a corpse disappears before a replacement monster spawns. */
export const FIELD_MONSTER_RESPAWN_MIN_DELAY_MS = 5000;
export const FIELD_MONSTER_RESPAWN_MAX_DELAY_MS = 8000;

/**
 * Default field monster pool: light sprites with Korean display names.
 * Stats are tuned so a few auto-attacks fell each monster.
 */
export const FIELD_MONSTER_TEMPLATES: FieldMonsterTemplate[] = [
    {
        name: '슬라임',
        spriteName: 'slm',
        health: 60,
        damage: 4,
        movementSpeed: 25,
        attackSpeed: 25,
        followDistance: 4,
        attackDistance: 1,
        attackType: AttackType.Interrupt,
    },
    {
        name: '스콜피온',
        spriteName: 'scp',
        health: 90,
        damage: 5,
        movementSpeed: 35,
        attackSpeed: 30,
        followDistance: 4,
        attackDistance: 1,
        attackType: AttackType.Interrupt,
    },
    {
        name: '오크',
        spriteName: 'orc',
        health: 120,
        damage: 6,
        movementSpeed: 30,
        attackSpeed: 30,
        followDistance: 5,
        attackDistance: 1,
        attackType: AttackType.Interrupt,
    },
];
