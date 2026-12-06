import type { DefaultBodyType, HttpHandler, HttpResponseResolver } from 'msw'
import { HttpResponse } from 'msw'
import type * as Api from '~/api/generated'

type Factory = (...args: never[]) => HttpHandler
type Arg<F extends Factory> = NonNullable<Parameters<F>[0]>
type Info<F extends Factory> = Parameters<Exclude<Arg<F>, { body: unknown }>>[0]
/** The success body the API contract promises for an operation. */
export type Body<F extends Factory> = Extract<Arg<F>, { body: unknown }>['body']

export class Problem extends Error {
	constructor(readonly status: number, readonly code: string, detail: string, readonly args?: Record<string, unknown>) {
		super(detail)
	}
}

export const notFound = (what = 'item') => new Problem(404, 'not_found', `That ${what} doesn't exist.`)
export const unavailable = () => new Problem(403, 'demo_unavailable', 'This isn\'t available in the demo.')

export function problemResponse(problem: Problem) {
	const body: Api.Problem = { status: problem.status, code: problem.code, detail: problem.message, args: problem.args }
	return HttpResponse.json(body, { status: problem.status, headers: { 'Content-Type': 'application/problem+json' } })
}

let handlerOrigin = '*'

/** Handlers built after this answer only requests to this origin: the demo's own. */
export function scopeHandlersTo(origin: string) {
	handlerOrigin = origin
}

export const origin = () => handlerOrigin

/**
 * Binds a generated handler factory to a resolver whose return value must match the operation's response body,
 * so a contract change breaks the demo's typecheck. Return a Response for anything that isn't JSON.
 */
export function on<F extends Factory>(
	factory: F,
	resolve: (info: Info<F>) => Body<F> | Response | Promise<Body<F> | Response>,
	status = 200,
): HttpHandler {
	const resolver = (async (info: Info<F>) => {
		try {
			const result = await resolve(info)
			if (result instanceof Response) return result
			if (result === undefined || result === null) return new HttpResponse(null, { status: 204 })
			return HttpResponse.json(result as DefaultBodyType, { status })
		}
		catch (error) {
			if (error instanceof Problem) return problemResponse(error)
			throw error
		}
	}) as unknown as HttpResponseResolver
	return (factory as unknown as (resolver: never, options: { baseUrl: string }) => HttpHandler)(resolver as never, { baseUrl: handlerOrigin })
}

export function query(info: { request: Request }) {
	return new URL(info.request.url).searchParams
}
