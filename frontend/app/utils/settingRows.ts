import type { SettingSchema } from './workflow'

/** Whether a setting asks to share its row with the setting next to it. */
export function isHalf(schema: SettingSchema) {
	return schema['x-span'] === 'half'
}

export interface SettingRow<T> {
	/** One setting on its own row, or two half-width settings side by side. */
	items: T[]
	paired: boolean
	/** The first setting declared in the row, shown or not, so a row keeps its identity while one of its settings comes and goes. */
	first: T
}

/**
 * Groups the shown settings into rows. Half-width settings pair up in declaration order, counting hidden settings
 * too, so hiding a setting never pairs two that weren't declared side by side. A half-width setting whose partner
 * is hidden, or that has none, takes the whole row.
 */
export function settingRows<T>(declared: T[], schemaOf: (item: T) => SettingSchema, shown: (item: T) => boolean): SettingRow<T>[] {
	const rows: SettingRow<T>[] = []
	for (let i = 0; i < declared.length; i++) {
		const item = declared[i]!
		const next = declared[i + 1]
		const group = next !== undefined && isHalf(schemaOf(item)) && isHalf(schemaOf(next)) ? [item, next] : [item]
		i += group.length - 1
		const visible = group.filter(shown)
		if (visible.length) rows.push({ items: visible, paired: visible.length === 2, first: item })
	}
	return rows
}
