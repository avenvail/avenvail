import manifest from '../public/captures/manifest.json'

export type Box = { x: number, y: number, w: number, h: number }
type Entry = { width: number, height: number, boxes: Record<string, Box | { text: string }> }
const shots = manifest as Record<string, Entry>

export type ShotName = keyof typeof manifest

export function shotSize(name: ShotName) {
	return { width: shots[name]!.width, height: shots[name]!.height }
}

export function box(name: ShotName, key: string): Box {
	const b = shots[name]?.boxes[key]
	if (!b || !('x' in b)) throw new Error(`No box ${key} in ${name}`)
	return b
}

export function text(name: ShotName, key: string): string {
	const b = shots[name]?.boxes[key]
	if (!b || !('text' in b)) throw new Error(`No text ${key} in ${name}`)
	return b.text
}

export const center = (b: Box) => ({ x: b.x + b.w / 2, y: b.y + b.h / 2 })
export const nodes = (name: ShotName) => shots[name]!.boxes as Record<string, Box>
