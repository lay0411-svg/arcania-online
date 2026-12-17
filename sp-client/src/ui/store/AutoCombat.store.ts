import { Store } from '@tanstack/react-store';
import { EventBus } from '../../game/EventBus';
import { IN_UI_TOGGLE_AUTO_COMBAT } from '../../constants/EventNames';

interface AutoCombatState {
    /** Whether auto battle (auto hunt) is currently enabled. */
    enabled: boolean;
}

export const autoCombatStore = new Store<AutoCombatState>({ enabled: false });

/**
 * Turns auto battle on/off. Notifies the Phaser scene unless `notifyPhaser` is false
 * (used when the scene itself switches auto battle off, e.g. on player death or map change).
 */
export const setAutoCombat = (enabled: boolean, notifyPhaser = true) => {
    autoCombatStore.setState((state) => ({ ...state, enabled }));
    if (notifyPhaser) {
        EventBus.emit(IN_UI_TOGGLE_AUTO_COMBAT, enabled);
    }
};

export const toggleAutoCombat = () => {
    setAutoCombat(!autoCombatStore.state.enabled);
};

/** Resets the UI toggle without emitting back to Phaser. */
export const resetAutoCombatState = () => {
    autoCombatStore.setState((state) => ({ ...state, enabled: false }));
};
