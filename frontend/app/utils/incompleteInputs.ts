import type { InjectionKey } from 'vue'

/**
 * Inputs holding a half-entered value that isn't saved yet, such as a date still waiting for its time. Each entry
 * shows the input's message and focuses it, so a dialog can stay open instead of dropping the value.
 */
export const incompleteInputsKey: InjectionKey<Map<symbol, () => void>> = Symbol('incomplete-inputs')
