import { useCurrentFrame } from 'remotion'
import { DockerIcon, GitHubIcon } from '../components/BrandIcons'
import { progress } from '../components/motion'
import { Stage } from '../components/Stage'
import { at, cue } from '../timing'
import { color, ease, type } from '../tokens'

const s = (seconds: number) => at('ownership', seconds)

const phrases = [
	{ text: 'Open source.', note: 'AGPL-3.0', icon: 'github' },
	{ text: 'Self-hosted.', note: 'One container on your server', icon: 'docker' },
	{ text: 'No subscriptions.' },
	{ text: 'No lock-in.' },
] as const

const control = [
	{ title: 'Your infrastructure', body: 'Any machine that runs Docker' },
	{ title: 'Your storage', body: 'Local disk or an S3-compatible bucket' },
	{ title: 'Your files', body: 'In your library, on your terms' },
	{ title: 'Your AI provider', body: 'Anthropic, OpenAI, Gemini, Ollama, or none' },
]

export function Ownership() {
	const frame = useCurrentFrame()
	const end = s(78)
	const out = progress(frame, end - 16, 16, ease.in)
	return (
		<Stage>
			<div style={{ position: 'absolute', left: 200, top: 170, opacity: 1 - out, filter: out ? `blur(${out * 8}px)` : undefined }}>
				{phrases.map((phrase, i) => {
					const start = s(cue.ownershipPhrases[i]!)
					const next = cue.ownershipPhrases[i + 1]
					const p = progress(frame, start, 26)
					const rest = next ? progress(frame, s(next), 20) : progress(frame, s(cue.control), 20)
					return (
						<div key={phrase.text} style={{ display: 'flex', alignItems: 'baseline', gap: 40, height: 118, opacity: p, transform: `translateY(${(1 - p) * 30}px)`, filter: p < 1 ? `blur(${(1 - p) * 10}px)` : undefined }}>
							<div style={{ ...type.display, fontSize: 104, color: rest > 0 ? `rgba(250,250,250,${1 - rest * 0.55})` : color.text }}>{phrase.text}</div>
							{'note' in phrase && (
								<div style={{ ...type.body, color: color.subtle, display: 'flex', alignItems: 'center', gap: 12, opacity: progress(frame, start + 10, 20) }}>
									{phrase.icon === 'github' ? <GitHubIcon size={26} fill={color.subtle} /> : <DockerIcon size={28} fill={color.subtle} />}
									{phrase.note}
								</div>
							)}
						</div>
					)
				})}
			</div>
			<div style={{ position: 'absolute', left: 200, right: 200, top: 760, display: 'grid', gridTemplateColumns: 'repeat(4, 1fr)', gap: 48, opacity: 1 - out }}>
				{control.map((item, i) => {
					const p = progress(frame, s(cue.control) + i * 7, 24)
					return (
						<div key={item.title} style={{ opacity: p, transform: `translateY(${(1 - p) * 20}px)`, borderTop: `1px solid rgba(163,148,233,${0.15 + 0.35 * p})`, paddingTop: 22 }}>
							<div style={{ ...type.body, fontWeight: 600, color: color.text }}>{item.title}</div>
							<div style={{ ...type.body, fontSize: 22, color: color.muted, marginTop: 8 }}>{item.body}</div>
						</div>
					)
				})}
			</div>
		</Stage>
	)
}
