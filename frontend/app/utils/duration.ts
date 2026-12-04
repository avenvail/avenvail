import { parseDuration } from '@internationalized/date'

export type DurationUnit = 'seconds' | 'minutes' | 'hours' | 'days'

export const durationUnits: Record<DurationUnit, number> = { seconds: 1, minutes: 60, hours: 3600, days: 86400 }

export type DurationParts = Record<DurationUnit, number>

/** Days, hours, minutes and seconds of an ISO 8601 duration, or null when it has other units, fractions or a sign. */
export function durationParts(iso: string): DurationParts | null {
	let d: ReturnType<typeof parseDuration>
	try {
		d = parseDuration(iso)
	}
	catch {
		return null
	}
	const parts = { days: d.days, hours: d.hours, minutes: d.minutes, seconds: d.seconds }
	if (iso.startsWith('-') || d.years || d.months || d.weeks || !Object.values(parts).every(Number.isInteger)) return null
	return parts
}

export function readDuration(iso: string): { amount: number, unit: DurationUnit } | null {
	const parts = durationParts(iso)
	if (!parts) return null
	const seconds = (Object.keys(parts) as DurationUnit[]).reduce((sum, u) => sum + parts[u] * durationUnits[u], 0)
	const unit = (['days', 'hours', 'minutes'] as const).find(u => seconds % durationUnits[u] === 0) ?? 'seconds'
	return { amount: seconds / durationUnits[unit], unit }
}

export function isoDuration(amount: number, unit: DurationUnit) {
	return unit === 'days' ? `P${amount}D` : `PT${amount}${unit[0]!.toUpperCase()}`
}
