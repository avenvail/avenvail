export type DurationUnit = 'seconds' | 'minutes' | 'hours' | 'days'

export const durationUnits: Record<DurationUnit, number> = { seconds: 1, minutes: 60, hours: 3600, days: 86400 }

const pattern = /^P(?:(\d+)D)?(?:T(?:(\d+)H)?(?:(\d+)M)?(?:(\d+)S)?)?$/

export function readDuration(iso: string): { amount: number, unit: DurationUnit } | null {
	const m = pattern.exec(iso)
	if (!m || iso === 'P' || iso.endsWith('T')) return null
	const seconds = Number(m[1] ?? 0) * 86400 + Number(m[2] ?? 0) * 3600 + Number(m[3] ?? 0) * 60 + Number(m[4] ?? 0)
	const unit = (['days', 'hours', 'minutes'] as const).find(u => seconds % durationUnits[u] === 0) ?? 'seconds'
	return { amount: seconds / durationUnits[unit], unit }
}

export function isoDuration(amount: number, unit: DurationUnit) {
	return unit === 'days' ? `P${amount}D` : `PT${amount}${unit[0]!.toUpperCase()}`
}
