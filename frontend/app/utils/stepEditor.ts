import type { InjectionKey, Ref } from 'vue'

/** Whether the step editor around a setting is open. Not provided in the side panel. */
export const stepEditorOpenKey: InjectionKey<Readonly<Ref<boolean>>> = Symbol('step-editor-open')
