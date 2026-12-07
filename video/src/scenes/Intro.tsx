import { AbsoluteFill, useCurrentFrame } from 'remotion'
import { AppWindow } from '../components/AppWindow'
import { Camera } from '../components/Camera'
import { Headline } from '../components/Headline'
import { Lockup } from '../components/Logo'
import { keyframes, progress } from '../components/motion'
import { Shot } from '../components/Shot'
import { Stage } from '../components/Stage'
import { at, cue } from '../timing'
import { color, ease, type } from '../tokens'
import { libraryOpening } from './Library'

const HEIGHT = 120
const WIDTH = HEIGHT * 5.98
// Where the sidebar logo sits on screen once the library is framed at its opening zoom.
const target = { left: (19 - 960) * libraryOpening.zoom + 960, top: (28 - 540) * libraryOpening.zoom + 540, scale: (14.4 * libraryOpening.zoom) / HEIGHT }

export function Intro() {
	const frame = useCurrentFrame()
	const meet = at('intro', cue.meet)
	const tagline = at('intro', cue.tagline)
	const reveal = at('intro', cue.appReveal)
	const end = at('intro', 18)
	const lift = keyframes(frame, [[meet - 4, 0], [meet + 20, 96]], ease.inOut)
	const fly = progress(frame, reveal, 36, ease.inOut)
	const shrink = progress(frame, reveal, 30, ease.out)
	const app = progress(frame, reveal + 10, end - reveal - 10, ease.out)
	const left = 960 - WIDTH / 2 + (target.left - (960 - WIDTH / 2)) * fly
	const top = 540 - lift + (target.top - (540 - lift)) * fly
	const scale = 1 + (target.scale - 1) * shrink
	return (
		<Stage>
			{app > 0 && (
				<Camera keys={[{ at: reveal, x: 960, y: 540, zoom: libraryOpening.zoom + 0.06 }, { at: end, ...libraryOpening }]}>
					<div style={{ opacity: app }}>
						<AppWindow>
							<Shot name="library" />
						</AppWindow>
					</div>
				</Camera>
			)}
			<div style={{ position: 'absolute', left, top, transform: `translateY(-50%) scale(${scale})`, transformOrigin: '0 50%', opacity: 1 - progress(frame, reveal + 30, 10) }}>
				<Lockup height={HEIGHT} />
			</div>
			<AbsoluteFill style={{ display: 'grid', placeItems: 'center', paddingTop: 150 }}>
				<div style={{ position: 'absolute', top: 540 + 30 }}>
					<Headline lines={['Meet Avenvail.']} start={meet + 6} end={tagline - 10} style={{ ...type.headline, fontSize: 64, color: color.text }} />
				</div>
				<div style={{ position: 'absolute', top: 540 + 30, display: 'flex', gap: 22 }}>
					{['Your files.', 'Your infrastructure.', 'Your rules.'].map((phrase, i) => (
						<Headline key={phrase} lines={[phrase]} start={tagline + i * 12} end={reveal - 6} style={{ ...type.headline, fontSize: 64, color: i === 2 ? color.text : color.muted }} />
					))}
				</div>
			</AbsoluteFill>
		</Stage>
	)
}
