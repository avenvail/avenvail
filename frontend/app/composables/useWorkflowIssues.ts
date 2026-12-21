interface WorkflowIssuesOptions {
	serverIssues: Readonly<Ref<ValidationIssue[]>>
	waitZone: () => string | null
	/** Replaces the server's issues with the ones a rejected test or publish returned. */
	applyIssues: (issues: ValidationIssue[]) => void
	steps: () => { id: string, node: NodeItem | undefined, settings: Record<string, unknown> }[]
}

/** The draft's validation issues and which of them the editor shows yet. */
export function useWorkflowIssues(o: WorkflowIssuesOptions) {
	const { t } = useI18n()
	const toast = useToast()

	const modelIssues = useAiModelIssues(o.steps)
	// Validate the wall time immediately, including after an unsaved change of workflow zone.
	const waitIssues = computed(() => {
		const zone = o.waitZone()
		const result: ValidationIssue[] = []
		if (!zone) return result
		for (const step of o.steps()) {
			const value = step.settings?.until
			if (step.node?.id !== 'avenvail.core.wait' || typeof value !== 'string') continue
			const { input, gap } = waitInputTime(value, zone)
			if (gap) result.push({
				severity: 'error', code: 'wait_time_invalid', stepId: step.id, path: '/until',
				message: t('automations.waitTimeInvalid', { time: input.replace('T', ' '), zone }),
			})
		}
		return result
	})
	const issues = computed(() => [
		...o.serverIssues.value.filter(i => i.code !== 'wait_time_invalid' || !waitIssues.value.some(w => w.stepId === i.stepId)),
		...waitIssues.value,
		...modelIssues.value,
	])
	const errors = computed(() => issues.value.filter(i => i.severity === 'error'))
	const attempted = ref(false)
	const touched = ref(new Set<string>())
	const problemsOpen = ref(false)

	function touch(stepId: string, path: string) {
		const key = `${stepId}|${path}`
		if (!touched.value.has(key)) touched.value = new Set(touched.value).add(key)
	}

	function shown(issue: ValidationIssue) {
		if (attempted.value || issue.code !== 'setting_required' || !issue.stepId || !issue.path) return true
		for (const key of touched.value) {
			const [stepId, path] = [key.slice(0, key.indexOf('|')), key.slice(key.indexOf('|') + 1)]
			if (stepId === issue.stepId && (issue.path === path || issue.path.startsWith(`${path}/`))) return true
		}
		return false
	}

	/** Shows every problem and warns when errors block a test or publish. */
	function blocked() {
		if (!errors.value.length) return false
		attempted.value = true
		problemsOpen.value = true
		toast.add({ title: t('automations.problems.blocked'), description: t('automations.problems.blockedHelp'), color: 'error', icon: 'i-lucide-circle-alert' })
		return true
	}

	/** Shows the issues from a workflow_invalid error. */
	function fromProblem(e: unknown) {
		const data = (e as { data?: Problem }).data
		if (data?.code !== 'workflow_invalid' || !Array.isArray(data.args?.issues)) return
		o.applyIssues(data.args.issues as ValidationIssue[])
		attempted.value = true
		problemsOpen.value = true
	}

	return { issues, errors, attempted, problemsOpen, touch, shown, blocked, fromProblem }
}
