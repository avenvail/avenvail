import type { ReactNode } from 'react'
import { color } from '../tokens'

/** The app at 1920x1080 in a thin frame with a soft shadow, so it reads as a window when the camera pulls back. */
export function AppWindow({ children, width = 1920, height = 1080, radius = 18, dim = 0 }: { children: ReactNode, width?: number, height?: number, radius?: number, dim?: number }) {
	return (
		<div style={{ position: 'absolute', left: 0, top: 0, width, height, borderRadius: radius, overflow: 'hidden', background: color.app, boxShadow: '0 50px 140px rgba(0,0,0,0.55), 0 0 0 1px rgba(255,255,255,0.08)' }}>
			{children}
			{dim > 0 && <div style={{ position: 'absolute', inset: 0, background: color.stage, opacity: dim }} />}
		</div>
	)
}
