import raw from './timing.json'

export const timing = raw
export const fps = raw.fps
export const beat = 60 / raw.bpm
export const f = (seconds: number) => Math.round(seconds * fps)
export const durationInFrames = f(raw.duration)

export type SceneName = keyof typeof raw.scenes
export const scene = (name: SceneName) => {
	const [start, end] = raw.scenes[name]
	return { from: f(start), durationInFrames: f(end - start), start }
}
/** A cue as a frame relative to a scene's start. */
export const at = (name: SceneName, seconds: number) => f(seconds - raw.scenes[name][0])
export const cue = raw.cues

/** Start time of each workflow step's run, in seconds, from the beats in timing.json. */
export const runSteps = (() => {
	let t = raw.cues.runStart
	return raw.cues.runBeats.map((beats) => {
		const start = t
		t += beats * beat
		return { start, end: t }
	})
})()
