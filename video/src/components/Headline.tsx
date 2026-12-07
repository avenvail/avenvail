import type { CSSProperties } from 'react'
import { useCurrentFrame } from 'remotion'
import { color, ease, type } from '../tokens'
import { progress } from './motion'

/**
 * Lines that rise into place one after another and leave together. Frames are relative to the parent sequence.
 */
export function Headline({ lines, start, stagger = 10, end, style, lineStyle, align = 'center' }: { lines: string[], start: number, stagger?: number, end?: number, style?: CSSProperties, lineStyle?: (i: number) => CSSProperties, align?: 'center' | 'left' }) {
	const frame = useCurrentFrame()
	const out = end === undefined ? 0 : progress(frame, end, 14, ease.in)
	return (
		<div style={{ display: 'flex', flexDirection: 'column', alignItems: align === 'center' ? 'center' : 'flex-start', textAlign: align, color: color.text, ...type.headline, ...style, opacity: 1 - out, transform: `translateY(${-12 * out}px)`, filter: out ? `blur(${6 * out}px)` : undefined }}>
			{lines.map((line, i) => {
				const p = progress(frame, start + i * stagger, 26)
				return (
					<div key={line + i} style={{ opacity: p, transform: `translateY(${(1 - p) * 28}px)`, filter: p < 1 ? `blur(${(1 - p) * 10}px)` : undefined, ...lineStyle?.(i) }}>
						{line}
					</div>
				)
			})}
		</div>
	)
}
