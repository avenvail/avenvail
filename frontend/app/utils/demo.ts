/** What a step type says about itself that tells whether the demo can run it. */
export interface DemoNodeTraits { id: string, kind: string, externalProcessing: boolean, externalMutation: boolean, resourceClass: string }

/** Steps the public demo never really runs because they would reach an AI model, OCR engine or another service. */
export function simulatedInDemo(node: DemoNodeTraits | null | undefined) {
	return !!node && node.kind !== 'trigger' && (node.externalProcessing || node.externalMutation || ['ai', 'external', 'cpu'].includes(node.resourceClass) || node.id === 'avenvail.core.save-file')
}
