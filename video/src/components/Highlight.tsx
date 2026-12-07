import { useCurrentFrame } from 'remotion'
import type { Box } from '../captures'
import { color } from '../tokens'
import { visible } from './motion'

/** A brand-coloured ring around part of the UI, in content coordinates. */
export function Highlight({ box, start, end, pad = 6, radius = 10 }: { box: Box, start: number, end: number, pad?: number, radius?: number }) {
	const frame = useCurrentFrame()
	const o = visible(frame, start, end, 10, 10)
	if (o <= 0) return null
	return (
		<div style={{ position: 'absolute', left: box.x - pad, top: box.y - pad, width: box.w + pad * 2, height: box.h + pad * 2, borderRadius: radius, border: `2px solid ${color.mark}`, boxShadow: `0 0 0 6px rgba(163,148,233,0.14), 0 0 40px rgba(163,148,233,0.25)`, opacity: o, transform: `scale(${1.03 - 0.03 * o})` }} />
	)
}
