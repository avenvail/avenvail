import { afterEach, describe, expect, it } from 'vitest'
import { withSetup } from './helpers'

type Row = { id: string, label?: string }

function slug(name: string) {
	return name.toLowerCase().replace(/[^a-z0-9]+/g, '-').replace(/^-+|-+$/g, '') || 'row'
}

const cleanups: (() => void)[] = []

afterEach(() => {
	for (const cleanup of cleanups.splice(0)) cleanup()
})

async function setup(initial: Row[] = [], issues: ValidationIssue[] = []) {
	const model = ref<unknown>(initial)
	const root = ref<HTMLElement | null>(null)
	const { result, unmount } = await withSetup(() => {
		const rows = useNamedRows<Row>({
			model,
			stateKey: `named-rows-test:${Math.random()}`,
			keyOf: row => row.id,
			makeKey: (name, except): string => {
				const taken = new Set(((model.value ?? []) as Row[]).filter((_, i) => i !== except).map(r => r.id))
				let id = slug(name)
				for (let n = 2; taken.has(id); n++) id = `${slug(name)}-${n}`
				return id
			},
			name: row => row.label?.trim() ?? '',
			requiredMessage: () => 'Name is required',
			duplicateMessage: () => 'Name is used twice',
			issues: () => issues,
			path: () => '/categories',
			root,
			inputAttribute: 'data-row-index',
		})
		return rows
	})
	cleanups.push(unmount)
	return { rows: result, model, root }
}

function rename(r: Awaited<ReturnType<typeof setup>>['rows'], index: number, label: string) {
	const id = r.rekey(index, label)
	r.commit(r.rows.value.map((row, i) => i === index ? { ...row, id, label } : row))
}

describe('useNamedRows', () => {
	it('lets a new row\'s key follow its name until the name is settled', async () => {
		const { rows } = await setup()
		rows.markProvisional('row')
		rows.commit([{ id: 'row' }])

		rename(rows, 0, 'Receipts')
		expect(rows.rows.value[0]!.id).toBe('receipts')
		rows.settle(0)
		rename(rows, 0, 'Invoices')

		expect(rows.rows.value[0]).toEqual({ id: 'receipts', label: 'Invoices' })
	})

	it('keeps an existing row\'s key when it is renamed', async () => {
		const { rows } = await setup([{ id: 'kept', label: 'Old' }])
		rename(rows, 0, 'New')
		expect(rows.rows.value[0]!.id).toBe('kept')
	})

	it('keeps following the name while a provisional row has no name', async () => {
		const { rows } = await setup()
		rows.markProvisional('row')
		rows.commit([{ id: 'row' }])
		rows.settle(0)
		rename(rows, 0, 'Photos')
		expect(rows.rows.value[0]!.id).toBe('photos')
	})

	it('reports a missing name only once the row was left, and duplicate names', async () => {
		const { rows } = await setup([{ id: 'a', label: '' }, { id: 'b', label: 'Docs' }, { id: 'c', label: ' docs ' }])
		expect(rows.rowError(0)).toBeUndefined()
		rows.settle(0)
		expect(rows.rowError(0)).toBe('Name is required')
		expect(rows.rowError(1)).toBeUndefined()
		expect(rows.rowError(2)).toBe('Name is used twice')

		rows.resetTouched()
		expect(rows.rowError(0)).toBeUndefined()
	})

	it('shows the server\'s error for a row', async () => {
		const issue = { severity: 'error', code: 'x', message: 'Too long', path: '/categories/1/label' } as ValidationIssue
		const { rows } = await setup([{ id: 'a', label: 'A' }, { id: 'b', label: 'B' }], [issue])
		expect(rows.rowError(0)).toBeUndefined()
		expect(rows.rowError(1)).toBe('Too long')
	})

	it('clears the setting when the last row goes', async () => {
		const { rows, model } = await setup([{ id: 'a', label: 'A' }])
		rows.commit([])
		expect(model.value).toBeUndefined()
		expect(rows.rows.value).toEqual([])
	})

	it('focuses a row\'s name once it renders', async () => {
		const { rows, root } = await setup([{ id: 'a', label: 'A' }])
		const container = document.createElement('div')
		document.body.append(container)
		root.value = container
		rows.focusRow(1)
		rows.commit([...rows.rows.value, { id: 'b', label: '' }])
		const input = document.createElement('input')
		input.setAttribute('data-row-index', '1')
		container.append(input)
		rows.commit([...rows.rows.value])
		await nextTick()
		expect(document.activeElement).toBe(input)
		container.remove()
	})
})
