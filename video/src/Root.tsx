import { Composition } from 'remotion'
import { LaunchFilm } from './LaunchFilm'
import { durationInFrames, fps } from './timing'
import { size } from './tokens'

export function Root() {
	return <Composition id="LaunchFilm" component={LaunchFilm} durationInFrames={durationInFrames} fps={fps} width={size.width} height={size.height} />
}
