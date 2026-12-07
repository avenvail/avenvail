import { AbsoluteFill, Audio, interpolate, Sequence, staticFile } from 'remotion'
import { Closing } from './scenes/Closing'
import { Intro } from './scenes/Intro'
import { Library } from './scenes/Library'
import { Ownership } from './scenes/Ownership'
import { Problem } from './scenes/Problem'
import { Sharing } from './scenes/Sharing'
import { Workflow } from './scenes/Workflow'
import { soundtrack } from './soundtrack'
import { durationInFrames, f, scene, type SceneName } from './timing'
import { color } from './tokens'

const scenes: [SceneName, () => React.JSX.Element][] = [
	['problem', Problem],
	['intro', Intro],
	['library', Library],
	['workflow', Workflow],
	['sharing', Sharing],
	['ownership', Ownership],
	['closing', Closing],
]

export function LaunchFilm() {
	return (
		<AbsoluteFill style={{ background: color.stage }}>
			{scenes.map(([name, Scene]) => {
				const { from, durationInFrames: length } = scene(name)
				return (
					<Sequence key={name} name={name} from={from} durationInFrames={length}>
						<Scene />
					</Sequence>
				)
			})}
			<Audio
				src={staticFile(soundtrack.src)}
				volume={frame => soundtrack.volume * interpolate(frame, [durationInFrames - f(soundtrack.fadeOutSeconds), durationInFrames], [1, 0], { extrapolateLeft: 'clamp', extrapolateRight: 'clamp' })}
			/>
		</AbsoluteFill>
	)
}
