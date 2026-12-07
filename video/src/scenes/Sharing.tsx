import { useCurrentFrame } from 'remotion'
import { AppWindow } from '../components/AppWindow'
import { BrowserWindow, CHROME } from '../components/BrowserWindow'
import { Camera, cameraAt, type CameraKey } from '../components/Camera'
import { Caption } from '../components/Caption'
import { Cursor, type CursorKey } from '../components/Cursor'
import { Highlight } from '../components/Highlight'
import { keyframes, progress } from '../components/motion'
import { Shot, ShotTrack } from '../components/Shot'
import { Stage } from '../components/Stage'
import { box, center, text } from '../captures'
import { at, cue } from '../timing'
import { color, ease, font } from '../tokens'

const s = (seconds: number) => at('sharing', seconds)

// Admin window framed on the left while the recipient's browser is in front, and the reverse.
const side = (screenX: number, zoom: number) => ({ x: 960 - (screenX - 960) / zoom, y: 540, zoom })
const create = center(box('share-inspector', 'create'))
const createLink = center(box('share-dialog', 'create'))

const recipientIn = s(cue.sharePage)
const adminBack = s(cue.uploadRequest)
const recipientAgain = s(cue.uploadRequest + 1.2)
const line = s(cue.sharingLine)

const camera: CameraKey[] = [
	{ at: 0, x: 1290, y: 560, zoom: 1.32 },
	{ at: s(cue.share + 0.6), x: 1000, y: 560, zoom: 1.18 },
	{ at: s(cue.share + 1.3), x: 960, y: 690, zoom: 1.45 },
	{ at: s(cue.share + 2), x: 960, y: 690, zoom: 1.45 },
	{ at: s(cue.share + 2.3), x: 960, y: 540, zoom: 1.3 },
	{ at: recipientIn, x: 960, y: 540, zoom: 1.3 },
	{ at: recipientIn + 14, ...side(430, 0.5) },
	{ at: adminBack, ...side(430, 0.5) },
	{ at: adminBack + 14, x: 960, y: 540, zoom: 1.3 },
	{ at: recipientAgain, x: 960, y: 540, zoom: 1.3 },
	{ at: recipientAgain + 14, ...side(430, 0.5) },
]

// The browser comes forward on the right when the recipient's page is the subject.
const browserScale = (frame: number) => keyframes(frame, [[recipientIn, 0.6], [recipientIn + 14, 0.95], [adminBack, 0.95], [adminBack + 14, 0.6], [recipientAgain, 0.6], [recipientAgain + 14, 0.95]], ease.camera)
const browserX = (frame: number) => keyframes(frame, [[recipientIn, 2500], [recipientIn + 14, 1240], [adminBack, 1240], [adminBack + 14, 2500], [recipientAgain, 2500], [recipientAgain + 14, 1240]], ease.camera)

const adminShots = [
	{ at: 0, name: 'share-inspector' as const },
	{ at: s(cue.share + 0.6), name: 'share-dialog' as const },
	{ at: s(cue.share + 2.15), name: 'share-created' as const },
	{ at: adminBack, name: 'upload-request-created' as const },
]
const browserShots = [
	{ at: 0, name: 'public-share-locked' as const },
	{ at: recipientIn + 40, name: 'public-share' as const },
	{ at: recipientAgain - 2, name: 'public-upload-chosen' as const },
	{ at: recipientAgain + 30, name: 'public-upload-sent' as const },
]

const adminCursor: CursorKey[] = [
	{ at: 0, x: 1500, y: 700 },
	{ at: s(cue.share + 0.45), ...create, click: true },
	{ at: s(cue.share + 1.6), ...create },
	{ at: s(cue.share + 2.05), ...createLink, click: true },
]

function Password({ start }: { start: number }) {
	const frame = useCurrentFrame()
	const typed = Math.max(0, Math.min(14, Math.floor((frame - start) / 1.4)))
	if (frame < start) return null
	return <div style={{ position: 'absolute', left: 456, top: 206, fontFamily: font.sans, fontSize: 18, letterSpacing: 2, color: '#18181b' }}>{'•'.repeat(typed)}</div>
}

function Recipient() {
	const frame = useCurrentFrame()
	if (frame < recipientIn - 2) return null
	const scale = browserScale(frame)
	const x = browserX(frame)
	const current = browserShots.filter(b => frame >= b.at).at(-1)!.name
	const url = text(current, 'url')
	const left = x - 640 * scale
	const top = 540 - (400 + CHROME / 2) * scale
	const pointer = (p: { x: number, y: number }) => ({ x: left + p.x * scale, y: top + (CHROME + p.y) * scale })
	const clickAt = frame >= recipientAgain ? { at: recipientAgain + 22, p: { x: 640, y: 333 } } : { at: recipientIn + 34, p: { x: 640, y: 266 } }
	const pos = pointer(frame >= recipientAgain ? clickAt.p : frame < recipientIn + 26 ? { x: 900, y: 420 } : clickAt.p)
	const pressed = frame >= clickAt.at && frame < clickAt.at + 6
	return (
		<>
			<div style={{ position: 'absolute', left, top, transform: `scale(${scale})`, transformOrigin: '0 0' }}>
				<BrowserWindow url={url}>
					<ShotTrack shots={browserShots} fade={6} />
					{frame < recipientIn + 40 && <Password start={recipientIn + 16} />}
				</BrowserWindow>
			</div>
			{scale > 0.9 && (frame < recipientIn + 46 || (frame >= recipientAgain + 8 && frame < recipientAgain + 30)) && (
				<svg width="30" height="38" viewBox="0 0 30 38" style={{ position: 'absolute', left: pos.x, top: pos.y, transform: `scale(${pressed ? 0.88 : 1})`, filter: 'drop-shadow(0 4px 10px rgba(0,0,0,0.35))' }}>
					<path d="M2 2 L2 30 L9.5 23.5 L14.5 35 L19 33 L14 21.5 L24 21.5 Z" fill="#fff" stroke="#111" strokeWidth="1.6" strokeLinejoin="round" />
				</svg>
			)}
		</>
	)
}

export function Sharing() {
	const frame = useCurrentFrame()
	const dimAdmin = Math.max(progress(frame, recipientIn, 14) * (1 - progress(frame, adminBack, 14)), progress(frame, recipientAgain, 14)) * 0.45 + progress(frame, line - 6, 20) * 0.3
	const z = cameraAt(frame, camera).zoom
	return (
		<Stage>
			<Camera keys={camera}>
				<AppWindow dim={dimAdmin} radius={18 / Math.min(1, z)}>
					<ShotTrack shots={adminShots} />
					<Highlight box={{ x: 692, y: 600, w: 536, h: 228 }} start={s(cue.share + 1.2)} end={s(cue.share + 2.05)} pad={4} />
					<Highlight box={{ x: 692, y: 520, w: 536, h: 44 }} start={s(cue.share + 2.3)} end={recipientIn} pad={4} />
					<Highlight box={{ ...box('upload-request-created', 'dialog'), y: box('upload-request-created', 'dialog').y + 130, h: 90 }} start={adminBack + 10} end={recipientAgain} pad={4} />
				</AppWindow>
			</Camera>
			<Cursor keys={adminCursor} camera={camera} show={s(cue.share + 0.1)} hide={s(cue.share + 2.2)} />
			<Recipient />
			<div style={{ position: 'absolute', inset: 0, background: color.stage, opacity: progress(frame, line - 6, 20) * 0.35, pointerEvents: 'none' }} />
			<Caption lines={['Share what you need.', 'Keep control of what you own.']} start={line} end={s(67.7)} stagger={24} />
		</Stage>
	)
}
