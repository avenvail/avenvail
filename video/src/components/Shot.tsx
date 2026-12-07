import type { CSSProperties } from 'react'
import { Img, staticFile, useCurrentFrame } from 'remotion'
import { type ShotName, shotSize } from '../captures'
import { progress } from './motion'

export function Shot({ name, style }: { name: ShotName, style?: CSSProperties }) {
	const { width, height } = shotSize(name)
	return <Img src={staticFile(`captures/${name}.png`)} style={{ position: 'absolute', left: 0, top: 0, width, height, ...style }} />
}

/** Shows the latest shot whose `at` has passed, crossfading from the one before. */
export function ShotTrack({ shots, fade = 5 }: { shots: { at: number, name: ShotName }[], fade?: number }) {
	const frame = useCurrentFrame()
	let index = 0
	shots.forEach((s, i) => { if (frame >= s.at) index = i })
	const current = shots[index]!
	const previous = index > 0 ? shots[index - 1] : undefined
	const mix = previous ? progress(frame, current.at, fade) : 1
	return (
		<>
			{previous && mix < 1 && <Shot name={previous.name} />}
			<Shot name={current.name} style={{ opacity: mix }} />
		</>
	)
}
