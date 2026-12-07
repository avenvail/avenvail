import type { ReactNode } from 'react'
import { useCurrentFrame } from 'remotion'
import { ease, size } from '../tokens'
import { keyframes } from './motion'

/** A camera move: at `at` (scene frame) the point (x, y) of the content is centred at `zoom`. */
export type CameraKey = { at: number, x: number, y: number, zoom: number }

export function cameraAt(frame: number, keys: CameraKey[]) {
	const k = (prop: 'x' | 'y' | 'zoom') => keyframes(frame, keys.map(key => [key.at, key[prop]]), ease.camera)
	const x = k('x')
	const y = k('y')
	const zoom = k('zoom')
	return {
		x,
		y,
		zoom,
		toScreen: (p: { x: number, y: number }) => ({ x: (p.x - x) * zoom + size.width / 2, y: (p.y - y) * zoom + size.height / 2 }),
	}
}

export function Camera({ keys, children }: { keys: CameraKey[], children: ReactNode }) {
	const frame = useCurrentFrame()
	const { x, y, zoom } = cameraAt(frame, keys)
	return (
		<div style={{ position: 'absolute', inset: 0, transformOrigin: '0 0', transform: `translate(${size.width / 2}px, ${size.height / 2}px) scale(${zoom}) translate(${-x}px, ${-y}px)` }}>
			{children}
		</div>
	)
}
