import { useStore } from '@tanstack/react-store';
import { autoCombatStore, toggleAutoCombat } from '../store/AutoCombat.store';

/**
 * Desktop auto battle toggle. On touch devices the same toggle lives in the TouchControls
 * overlay; both read/write the shared autoCombatStore so the state stays in sync.
 */
export function AutoCombatButton() {
    const enabled = useStore(autoCombatStore, (state) => state.enabled);
    return (
        <button
            type="button"
            className={`auto-combat-fab ${enabled ? 'auto-combat-fab--on' : ''}`}
            onClick={() => toggleAutoCombat()}
            aria-pressed={enabled}
            aria-label={enabled ? '자동 사냥 끄기' : '자동 사냥 켜기'}
        >
            <span className="auto-combat-fab__icon">⚡</span>
            <span className="auto-combat-fab__label">자동 사냥</span>
            <span className="auto-combat-fab__state">{enabled ? 'ON' : 'OFF'}</span>
        </button>
    );
}
