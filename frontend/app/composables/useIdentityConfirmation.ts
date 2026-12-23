import * as Api from '~/api/generated'

/** The ways the server accepts to confirm who you are, from an identity_confirmation_required problem. */
export interface ConfirmationMethods {
	password: boolean
	code: boolean
	passkey: boolean
	sso: string | null
	proxy?: boolean
}

interface ConfirmationRequest {
	methods: ConfirmationMethods
	resolve: (confirmed: boolean) => void
}

export const identityConfirmationRequired = 'identity_confirmation_required'

const pending = shallowRef<ConfirmationRequest | null>(null)

/** The methods in an error that asks to confirm identity, or null for any other error. */
export function confirmationMethods(error: unknown): ConfirmationMethods | null {
	const problem = (error as { data?: Problem } | undefined)?.data
	return problem?.code === identityConfirmationRequired ? problem.args as unknown as ConfirmationMethods : null
}

/**
 * Runs actions that change how the person signs in. When the server asks to confirm identity first, it opens the
 * confirmation dialog and runs the action again once confirmed. Resolves to undefined when the person cancels.
 */
export function useIdentityConfirmation() {
	function ask(methods: ConfirmationMethods): Promise<boolean> {
		pending.value?.resolve(false)
		return new Promise((resolve) => {
			pending.value = { methods, resolve }
		})
	}

	function settle(confirmed: boolean) {
		const request = pending.value
		pending.value = null
		request?.resolve(confirmed)
	}

	async function run<T>(action: () => Promise<T>): Promise<T | undefined> {
		try {
			return await action()
		}
		catch (e) {
			const methods = confirmationMethods(e)
			if (!methods) throw e
			if (!await ask(methods)) return undefined
			return await action()
		}
	}

	/** True once the person has confirmed recently, asking them when needed. */
	async function ensure(): Promise<boolean> {
		return (await run(async () => {
			await Api.getIdentityConfirmation()
			return true
		})) === true
	}

	return { pending: readonly(pending), run, ensure, settle }
}
