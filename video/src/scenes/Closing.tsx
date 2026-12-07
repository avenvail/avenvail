import { AbsoluteFill, useCurrentFrame } from 'remotion'
import { GitHubIcon } from '../components/BrandIcons'
import { Headline } from '../components/Headline'
import { Lockup } from '../components/Logo'
import { keyframes, progress } from '../components/motion'
import { Stage } from '../components/Stage'
import { at, cue } from '../timing'
import { color, ease, type } from '../tokens'

const s = (seconds: number) => at('closing', seconds)

export function Closing() {
	const frame = useCurrentFrame()
	const logo = s(cue.closingLogo)
	const line = s(cue.closingLine)
	const endCard = s(cue.endCard)
	const lift = keyframes(frame, [[line - 8, 0], [line + 16, 80], [endCard - 10, 80], [endCard + 16, 110]], ease.inOut)
	const card = progress(frame, endCard + 6, 30)
	const fadeOut = progress(frame, s(89), 28, ease.in)
	return (
		<Stage>
			<AbsoluteFill style={{ opacity: 1 - fadeOut }}>
				<div style={{ position: 'absolute', left: '50%', top: 540 - lift, transform: 'translate(-50%, -50%)' }}>
					<Lockup height={130} start={logo} />
				</div>
				<div style={{ position: 'absolute', left: 0, right: 0, top: 560 }}>
					<Headline lines={['More than file storage.', 'Make your files work for you.']} start={line} stagger={40} end={endCard - 16} style={{ fontSize: 64 }} lineStyle={i => (i === 0 ? { color: color.muted } : {})} />
				</div>
				<div style={{ position: 'absolute', left: 0, right: 0, top: 590, display: 'flex', flexDirection: 'column', alignItems: 'center', gap: 26, opacity: card, transform: `translateY(${(1 - card) * 20}px)` }}>
					<div style={{ ...type.headline, fontSize: 60, color: color.text }}>avenvail.dev</div>
					<div style={{ ...type.body, color: color.muted, display: 'flex', alignItems: 'center', gap: 14 }}>
						<GitHubIcon size={28} fill={color.muted} />
						Available now on GitHub.
					</div>
				</div>
			</AbsoluteFill>
		</Stage>
	)
}
