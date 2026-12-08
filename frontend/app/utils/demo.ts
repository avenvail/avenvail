// What the public demo (demo.avenvail.dev) does with each feature. The demo layer and the app both read this,
// so the simulator and the labels the visitor sees can't disagree.

/** What a step type says about itself. */
export interface DemoNodeTraits { id: string, kind: string }

/** Steps the demo really runs on its in-tab library. Every other step is simulated, including new ones until the demo learns them. */
export const demoRealSteps: ReadonlySet<string> = new Set([
	'avenvail.core.condition',
	'avenvail.core.switch',
	'avenvail.core.set-values',
	'avenvail.core.generate-value',
	'avenvail.core.rename',
	'avenvail.core.move-to-folder',
	'avenvail.core.add-tags',
	'avenvail.core.remove-tags',
	'avenvail.core.set-field',
	'avenvail.core.add-attachment',
	'avenvail.core.create-share',
	'avenvail.core.trash',
	'avenvail.core.stop',
	'avenvail.core.load-content',
	'avenvail.media.read-metadata',
])

/** Triggers that fire by themselves in the demo. The rest (schedules, webhooks, intake) only run when tested or run by hand. */
export const demoLiveTriggers: ReadonlySet<string> = new Set([
	'avenvail.core.file-uploaded',
	'avenvail.core.paste-saved',
	'avenvail.core.tag-added',
	'avenvail.core.field-changed',
	'avenvail.core.manual',
])

const baseId = (type: string) => type.split('@')[0]!

export function simulatedInDemo(node: DemoNodeTraits | null | undefined) {
	return !!node && node.kind !== 'trigger' && !demoRealSteps.has(baseId(node.id))
}

export function triggerLiveInDemo(type: string) {
	return demoLiveTriggers.has(baseId(type))
}

/**
 * Settings pages the demo shows but doesn't let the visitor use. `blocked` pages would take credentials or reach a
 * server; `readonly` pages manage a real install. Pages not listed work normally.
 */
export const demoSettingsAccess: Readonly<Record<string, 'readonly' | 'blocked'>> = {
	'security': 'blocked',
	'password': 'blocked',
	'tokens': 'blocked',
	'imports': 'blocked',
	'clients': 'readonly',
	'sharex': 'readonly',
	'users': 'readonly',
	'authentication': 'readonly',
	'storage': 'readonly',
	'processing': 'readonly',
	'operations': 'readonly',
	'link-previews': 'readonly',
}

export function demoSettingsAccessFor(path: string) {
	const page = path.match(/^\/settings\/([^/]+)/)?.[1]
	return page ? demoSettingsAccess[page] ?? null : null
}

/** Window event the demo sends when its tab storage fills up or frees again; detail is `{ full: boolean }`. */
export const demoStorageEvent = 'avenvail-demo-storage'
