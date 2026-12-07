import { interpolate } from 'remotion'
import { ease } from '../tokens'

type EasingFn = (t: number) => number

/** Eases between keyframes `[frame, value]`, holding the ends. */
export function keyframes(frame: number, points: [number, number][], easing: EasingFn = ease.inOut) {
	if (frame <= points[0]![0]) return points[0]![1]
	for (let i = 1; i < points.length; i++) {
		const [f1, v1] = points[i]!
		const [f0, v0] = points[i - 1]!
		if (frame <= f1) return interpolate(frame, [f0, f1], [v0, v1], { easing, extrapolateLeft: 'clamp', extrapolateRight: 'clamp' })
	}
	return points.at(-1)![1]
}

/** 0 to 1 over `duration` frames from `start`. */
export function progress(frame: number, start: number, duration: number, easing: EasingFn = ease.out) {
	return interpolate(frame, [start, start + duration], [0, 1], { easing, extrapolateLeft: 'clamp', extrapolateRight: 'clamp' })
}

/** Fades in at `start` and out at `end`. */
export function visible(frame: number, start: number, end: number, fadeIn = 12, fadeOut = 12) {
	return Math.min(progress(frame, start, fadeIn), 1 - progress(frame, end - fadeOut, fadeOut, ease.in))
}

export function seeded(seed: number) {
	let s = seed >>> 0
	return () => {
		s = (s + 0x6D2B79F5) >>> 0
		let t = s
		t = Math.imul(t ^ (t >>> 15), t | 1)
		t ^= t + Math.imul(t ^ (t >>> 7), t | 61)
		return ((t ^ (t >>> 14)) >>> 0) / 4294967296
	}
}
