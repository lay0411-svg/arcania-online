/**
 * Spell definitions for the game.
 * Spells are identified by numeric ID and can be cast at world coordinates.
 */
export interface SpellConfig {
    /** Numeric ID for the spell */
    id: number;
    /** Display name for UI */
    name: string;
}

export const SPELL_ENERGY_BOLT_ID = 1;
export const SPELL_FIRE_BALL_ID = 2;
export const SPELL_FIRE_STRIKE_ID = 3;
export const SPELL_FIRE_WALL_ID = 4;
export const SPELL_CHILL_WIND_ID = 5;
export const SPELL_POISON_CLOUD_ID = 6;
export const SPELL_TRIPLE_ENERGY_BOLT_ID = 7;
export const SPELL_LIGHTNING_BOLT_ID = 8;
export const SPELL_SPIKE_FIELD_ID = 9;
export const SPELL_ICE_STORM_ID = 10;
export const SPELL_ICE_STRIKE_ID = 11;
export const SPELL_ENERGY_STRIKE_ID = 12;
export const SPELL_MASS_FIRE_STRIKE_ID = 13;
export const SPELL_MASS_CHILL_WIND_ID = 14;
export const SPELL_EARTHWORM_STRIKE_ID = 15;
export const SPELL_ARMOR_BREAK_ID = 16;
export const SPELL_BLOODY_SHOCK_WAVE_ID = 17;
export const SPELL_MASS_ICE_STRIKE_ID = 18;
export const SPELL_LIGHTNING_STRIKE_ID = 19;
export const SPELL_METEOR_STRIKE_ID = 20;
export const SPELL_MASS_LIGHTNING_STRIKE_ID = 21;
export const SPELL_BLIZZARD_ID = 22;
export const SPELL_EARTH_SHOCK_WAVE_ID = 23;
export const SPELL_MASS_BLIZZARD_ID = 24;

export const SPELLS: SpellConfig[] = [
    {
        id: SPELL_ENERGY_BOLT_ID,
        name: '에너지 볼트',
    },
    {
        id: SPELL_FIRE_BALL_ID,
        name: '파이어 볼',
    },
    {
        id: SPELL_FIRE_STRIKE_ID,
        name: '파이어 스트라이크',
    },
    {
        id: SPELL_FIRE_WALL_ID,
        name: '파이어 월',
    },
    {
        id: SPELL_CHILL_WIND_ID,
        name: '칠 윈드',
    },
    {
        id: SPELL_POISON_CLOUD_ID,
        name: '포이즌 클라우드',
    },
    {
        id: SPELL_TRIPLE_ENERGY_BOLT_ID,
        name: '트리플 에너지 볼트',
    },
    {
        id: SPELL_LIGHTNING_BOLT_ID,
        name: '라이트닝 볼트',
    },
    {
        id: SPELL_SPIKE_FIELD_ID,
        name: '스파이크 필드',
    },
    {
        id: SPELL_ICE_STORM_ID,
        name: '아이스 스톰',
    },
    {
        id: SPELL_ICE_STRIKE_ID,
        name: '아이스 스트라이크',
    },
    {
        id: SPELL_ENERGY_STRIKE_ID,
        name: '에너지 스트라이크',
    },
    {
        id: SPELL_MASS_FIRE_STRIKE_ID,
        name: '매스 파이어 스트라이크',
    },
    {
        id: SPELL_MASS_CHILL_WIND_ID,
        name: '매스 칠 윈드',
    },
    {
        id: SPELL_EARTHWORM_STRIKE_ID,
        name: '어스웜 스트라이크',
    },
    {
        id: SPELL_ARMOR_BREAK_ID,
        name: '아머 브레이크',
    },
    {
        id: SPELL_BLOODY_SHOCK_WAVE_ID,
        name: '블러디 쇼크 웨이브',
    },
    {
        id: SPELL_MASS_ICE_STRIKE_ID,
        name: '매스 아이스 스트라이크',
    },
    {
        id: SPELL_LIGHTNING_STRIKE_ID,
        name: '라이트닝 스트라이크',
    },
    {
        id: SPELL_METEOR_STRIKE_ID,
        name: '미티어 스트라이크',
    },
    {
        id: SPELL_MASS_LIGHTNING_STRIKE_ID,
        name: '매스 라이트닝 스트라이크',
    },
    {
        id: SPELL_BLIZZARD_ID,
        name: '블리자드',
    },
    {
        id: SPELL_EARTH_SHOCK_WAVE_ID,
        name: '어스 쇼크 웨이브',
    },
    {
        id: SPELL_MASS_BLIZZARD_ID,
        name: '매스 블리자드',
    },
];

export function getSpellById(id: number): SpellConfig | undefined {
    return SPELLS.find((s) => s.id === id);
}
