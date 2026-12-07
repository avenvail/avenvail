import { useCurrentFrame } from 'remotion'
import { color, ease, font } from '../tokens'
import { progress } from './motion'

/** The A+V mark. The A rises and the V settles from above, as two strokes of the same letterform. */
export function Mark({ size, start = 0, still = false, tint = color.mark }: { size: number, start?: number, still?: boolean, tint?: string }) {
	const frame = useCurrentFrame()
	const a = still ? 1 : progress(frame, start, 30)
	const v = still ? 1 : progress(frame, start + 8, 30)
	return (
		<svg width={size} height={size * 41 / 57} viewBox="7 13 57 41" style={{ overflow: 'visible' }}>
			<path d="M7 51L25 13L43 51H34L25 29L15 51Z" fill={tint} style={{ opacity: a, transform: `translateY(${(1 - a) * 14}px)` }} />
			<path d="M34 13L45 35L56 13H64L45 54L27 13Z" fill={tint} style={{ opacity: v * 0.65, transform: `translateY(${(1 - v) * -14}px)` }} />
		</svg>
	)
}

/** Mark and wordmark, as in the press kit lockup. `word` is 0..1 for the wordmark's reveal. */
export function Lockup({ height, start = 0, wordStart = 18, still = false }: { height: number, start?: number, wordStart?: number, still?: boolean }) {
	const frame = useCurrentFrame()
	const w = still ? 1 : progress(frame, start + wordStart, 34)
	const markWidth = height * 57 / 41
	return (
		<div style={{ display: 'flex', alignItems: 'center', gap: height * 0.34 }}>
			<Mark size={markWidth} start={start} still={still} />
			<div style={{ fontFamily: font.sans, fontWeight: 600, fontSize: height * 0.92, letterSpacing: `${-0.025 + (1 - w) * 0.06}em`, color: color.text, opacity: w, transform: `translateX(${(1 - w) * -16}px)`, lineHeight: 1, marginTop: -height * 0.12, clipPath: `inset(0 ${(1 - ease.out(w)) * 100}% 0 0)` }}>
				avenvail
			</div>
		</div>
	)
}
