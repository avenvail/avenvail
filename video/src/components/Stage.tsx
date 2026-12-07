import type { ReactNode } from 'react'
import { AbsoluteFill } from 'remotion'
import { color } from '../tokens'

export function Stage({ children }: { children: ReactNode }) {
	return (
		<AbsoluteFill style={{ background: color.stage, overflow: 'hidden' }}>
			<AbsoluteFill style={{ background: 'radial-gradient(ellipse 80% 70% at 50% 45%, rgba(163,148,233,0.06), transparent 70%)' }} />
			{children}
			<AbsoluteFill style={{ background: 'radial-gradient(ellipse 120% 100% at 50% 50%, transparent 60%, rgba(0,0,0,0.45))', pointerEvents: 'none' }} />
		</AbsoluteFill>
	)
}
