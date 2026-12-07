import { Img, staticFile, useCurrentFrame } from 'remotion'
import { AppWindow } from '../components/AppWindow'
import { Camera, type CameraKey } from '../components/Camera'
import { Caption } from '../components/Caption'
import { Cursor, type CursorKey } from '../components/Cursor'
import { Highlight } from '../components/Highlight'
import { keyframes, progress } from '../components/motion'
import { ShotTrack } from '../components/Shot'
import { Stage } from '../components/Stage'
import { box, center } from '../captures'
import { at, cue } from '../timing'
import { color, ease } from '../tokens'

export const libraryOpening = { x: 960, y: 540, zoom: 0.9 }

const s = (seconds: number) => at('library', seconds)

const drop = { x: 1120, y: 640 }
const photos = center(box('library', 'photos'))
const subject = center(box('library-photos', 'subject'))
const tags = center(box('library-inspector', 'tags'))
const search = center(box('library-search', 'search'))
const bakery = center(box('library-receipt', 'bakery'))
const newCards = ['first', 'second', 'third'].map(k => box('library-uploaded', k))

const camera: CameraKey[] = [
	{ at: 0, ...libraryOpening },
	{ at: s(cue.drop + 0.1), ...libraryOpening },
	{ at: s(cue.drop + 1.2), x: 860, y: 470, zoom: 1.4 },
	{ at: s(cue.folder - 0.7), x: 860, y: 470, zoom: 1.4 },
	{ at: s(cue.folder), x: 800, y: 470, zoom: 1.1 },
	{ at: s(cue.inspector + 0.2), x: 1000, y: 540, zoom: 1.05 },
	{ at: s(cue.inspector + 1), x: 1262, y: 640, zoom: 1.45 },
	{ at: s(cue.search - 0.6), x: 1262, y: 640, zoom: 1.45 },
	{ at: s(cue.search), x: 760, y: 260, zoom: 1.55 },
	{ at: s(cue.search + 0.9), x: 900, y: 360, zoom: 1.25 },
	{ at: s(cue.preview - 1.1), x: 1180, y: 640, zoom: 1.22 },
	{ at: s(cue.preview), x: 1180, y: 640, zoom: 1.22 },
	{ at: s(cue.preview + 0.4), x: 960, y: 540, zoom: 1.0 },
	{ at: s(32), x: 960, y: 540, zoom: 0.94 },
]

const cursor: CursorKey[] = [
	{ at: s(cue.drop - 1.3), x: 2150, y: 1180 },
	{ at: s(cue.drop), ...drop },
	{ at: s(cue.folder - 0.9), ...drop },
	{ at: s(cue.folder), ...photos, click: true },
	{ at: s(cue.inspector - 0.6), ...photos },
	{ at: s(cue.inspector - 0.15), ...subject, click: true },
	{ at: s(cue.inspector + 0.5), ...subject },
	{ at: s(cue.inspector + 1.1), ...tags, click: true },
	{ at: s(cue.search - 0.7), ...tags },
	{ at: s(cue.search - 0.1), ...search, click: true },
	{ at: s(cue.search + 0.9), x: search.x + 60, y: search.y + 40 },
	{ at: s(cue.preview - 1), ...bakery, click: true },
	{ at: s(cue.preview - 0.25), ...bakery, click: true },
	{ at: s(cue.preview - 0.1), ...bakery, click: true },
]

const shots = [
	{ at: 0, name: 'library' as const },
	{ at: s(cue.drop - 0.45), name: 'library-drop' as const },
	{ at: s(cue.drop + 0.1), name: 'library-uploaded' as const },
	{ at: s(cue.folder + 0.15), name: 'library-photos' as const },
	{ at: s(cue.inspector), name: 'library-inspector' as const },
	{ at: s(cue.inspector + 1.4), name: 'library-tagging' as const },
	{ at: s(cue.inspector + 2.1), name: 'library-tagged' as const },
	{ at: s(cue.search + 0.25), name: 'library-search' as const },
	{ at: s(cue.preview - 0.85), name: 'library-receipt' as const },
	{ at: s(cue.preview + 0.05), name: 'library-preview' as const },
]

/** Three photos dragged in from the desktop, as the browser shows a file drag. */
function DragGhost() {
	const frame = useCurrentFrame()
	const start = s(cue.drop - 1.3)
	const release = s(cue.drop)
	if (frame < start || frame > release + 10) return null
	const x = keyframes(frame, [[start, 2150], [release, drop.x]], ease.inOut)
	const y = keyframes(frame, [[start, 1180], [release, drop.y]], ease.inOut)
	const gone = progress(frame, release, 8)
	const p = { x: (x - libraryOpening.x) * libraryOpening.zoom + 960, y: (y - libraryOpening.y) * libraryOpening.zoom + 540 }
	return (
		<div style={{ position: 'absolute', left: p.x + 18, top: p.y + 22, opacity: 1 - gone, transform: `scale(${1 - gone * 0.3})`, transformOrigin: '0 0', zIndex: 40 }}>
			{['dordogne.webp', 'champlain.webp', 'komos.webp'].map((image, i) => (
				<Img key={image} src={staticFile(`media/${image}`)} style={{ position: 'absolute', left: i * 10, top: i * 8, width: 150, height: 104, objectFit: 'cover', borderRadius: 8, border: '2px solid rgba(255,255,255,0.85)', boxShadow: '0 16px 40px rgba(0,0,0,0.5)', transform: `rotate(${(i - 1) * 4}deg)`, opacity: 0.92 }} />
			))}
			<div style={{ position: 'absolute', left: 150, top: -6, minWidth: 30, height: 30, borderRadius: 15, background: color.mark, color: '#111', fontWeight: 700, fontSize: 17, display: 'grid', placeItems: 'center', fontFamily: 'Inter Variable' }}>3</div>
		</div>
	)
}

export function Library() {
	const frame = useCurrentFrame()
	const line = s(cue.libraryLine)
	const dim = progress(frame, line - 6, 20) * 0.55
	return (
		<Stage>
			<Camera keys={camera}>
				<AppWindow dim={dim}>
					<ShotTrack shots={shots} />
					{newCards.map((b, i) => <Highlight key={i} box={b} start={s(cue.drop + 0.4) + i * 4} end={s(cue.folder - 0.6)} pad={3} radius={12} />)}
					<Highlight box={box('library-tagged', 'tags')} start={s(cue.inspector + 2.2)} end={s(cue.search - 0.5)} pad={8} />
					<Highlight box={box('library-search', 'search')} start={s(cue.search + 0.25)} end={s(cue.preview - 1)} pad={4} />
					<Highlight box={{ ...box('library-receipt', 'fields'), h: 190 }} start={s(cue.preview - 0.7)} end={s(cue.preview)} pad={6} />
				</AppWindow>
			</Camera>
			<DragGhost />
			<Cursor keys={cursor} camera={camera} show={s(cue.drop - 1.3)} hide={s(cue.preview + 0.2)} />
			<Caption lines={['Everything in its place.']} start={line} end={s(31.7)} />
		</Stage>
	)
}
