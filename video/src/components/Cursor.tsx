import { useCurrentFrame } from 'remotion'
import { color, ease } from '../tokens'
import { cameraAt, type CameraKey } from './Camera'
import { keyframes, progress } from './motion'

/** A point the cursor travels to by `at`, in content coordinates. `click` presses there. */
export type CursorKey = { at: number, x: number, y: number, click?: boolean }

/**
 * Drawn above the camera so it keeps a constant size while the camera zooms. Moves along eased arcs between keys and
 * only appears between `show` and `hide`.
 */
export function Cursor({ keys, camera, show = keys[0]?.at ?? 0, hide = Infinity }: { keys: CursorKey[], camera: CameraKey[], show?: number, hide?: number }) {
	const frame = useCurrentFrame()
	if (!keys.length) return null
	const x = keyframes(frame, keys.map(k => [k.at, k.x]), ease.inOut)
	const y = keyframes(frame, keys.map(k => [k.at, k.y]), ease.inOut)
	const lift = Math.sin(Math.PI * segmentProgress(frame, keys)) * -24
	const p = cameraAt(frame, camera).toScreen({ x, y: y + lift / cameraAt(frame, camera).zoom })
	const opacity = Math.min(progress(frame, show - 8, 8), 1 - progress(frame, hide, 8))
	const click = keys.filter(k => k.click && frame >= k.at && frame < k.at + 18).at(-1)
	const press = click ? 1 - 0.14 * Math.sin(Math.PI * Math.min(1, (frame - click.at) / 6)) : 1
	const ring = click ? progress(frame, click.at, 16) : 0
	return (
		<div style={{ position: 'absolute', left: p.x, top: p.y, opacity, pointerEvents: 'none', zIndex: 50 }}>
			{click && <div style={{ position: 'absolute', left: -28 * ring, top: -28 * ring, width: 56 * ring, height: 56 * ring, borderRadius: '50%', border: `2px solid ${color.mark}`, opacity: 1 - ring }} />}
			<svg width="30" height="38" viewBox="0 0 30 38" style={{ transform: `scale(${press})`, transformOrigin: '2px 2px', filter: 'drop-shadow(0 4px 10px rgba(0,0,0,0.45))' }}>
				<path d="M2 2 L2 30 L9.5 23.5 L14.5 35 L19 33 L14 21.5 L24 21.5 Z" fill="#fff" stroke="#111" strokeWidth="1.6" strokeLinejoin="round" />
			</svg>
		</div>
	)
}

function segmentProgress(frame: number, keys: CursorKey[]) {
	for (let i = 1; i < keys.length; i++) {
		const a = keys[i - 1]!
		const b = keys[i]!
		if (frame >= a.at && frame <= b.at) {
			const distance = Math.hypot(b.x - a.x, b.y - a.y)
			return distance > 200 ? (frame - a.at) / Math.max(1, b.at - a.at) : 0
		}
	}
	return 0
}
