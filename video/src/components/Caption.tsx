import { AbsoluteFill, useCurrentFrame } from 'remotion'
import { color, ease } from '../tokens'
import { Headline } from './Headline'
import { progress } from './motion'

/** Large text over a scrim at the bottom left of a product shot. */
export function Caption({ lines, start, end, stagger = 18, side = 'bottom' }: { lines: string[], start: number, end: number, stagger?: number, side?: 'bottom' | 'left' }) {
	const frame = useCurrentFrame()
	const scrim = Math.min(progress(frame, start - 6, 20), 1 - progress(frame, end, 14, ease.in))
	if (frame < start - 6 || frame > end + 16) return null
	return (
		<AbsoluteFill style={{ pointerEvents: 'none' }}>
			<AbsoluteFill style={{ background: side === 'bottom' ? `linear-gradient(to top, ${color.stage} 8%, rgba(9,9,12,0.86) 34%, rgba(9,9,12,0) 62%)` : `linear-gradient(to right, ${color.stage} 10%, rgba(9,9,12,0.9) 38%, rgba(9,9,12,0) 62%)`, opacity: scrim }} />
			<div style={{ position: 'absolute', left: 128, bottom: 112 }}>
				<Headline lines={lines} start={start} stagger={stagger} end={end} align="left" lineStyle={i => (i > 0 ? { color: color.muted } : {})} />
			</div>
		</AbsoluteFill>
	)
}
