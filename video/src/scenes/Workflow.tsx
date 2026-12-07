import { AbsoluteFill, Img, staticFile, useCurrentFrame } from 'remotion'
import { AppWindow } from '../components/AppWindow'
import { Camera, type CameraKey } from '../components/Camera'
import { Caption } from '../components/Caption'
import { Highlight } from '../components/Highlight'
import { progress, visible } from '../components/motion'
import { Shot, ShotTrack } from '../components/Shot'
import { Stage } from '../components/Stage'
import { type Box, box, center, nodes, shotSize } from '../captures'
import { at, cue, f, runSteps } from '../timing'
import { color, ease, font, type } from '../tokens'

const s = (seconds: number) => at('workflow', seconds)

const canvas = shotSize('workflow-canvas')
const runCanvas = shotSize('workflow-canvas-run')
const editorNodes = nodes('workflow-canvas')
const runNodes = nodes('workflow-canvas-run')
const order = ['trigger', 'load', 'ocr', 'detect', 'extract', 'set-merchant', 'set-date', 'set-total', 'tag', 'move', 'notify'] as const
const steps = order.map((id, i) => ({ id, box: editorNodes[id]!, reveal: s(cue.canvas + 0.1 + i * 0.58), run: { start: s(runSteps[i]!.start), end: s(runSteps[i]!.end) } }))
const offset = { x: runNodes.trigger!.x - editorNodes.trigger!.x, y: runNodes.trigger!.y - editorNodes.trigger!.y }
// The dot grid repeats every 16 px, so a patch from this far above a node is empty canvas that lines up.
const EMPTY = 240

// What each step produced in the captured run (see the run page), shown as it finishes.
const results: Partial<Record<(typeof order)[number], string>> = {
	ocr: 'Text found',
	detect: 'Yes',
	extract: 'Lakeside Coffee Roasters · 2026-12-04 · 32.75',
	tag: 'receipts',
	move: 'Receipts',
	notify: 'Phone',
}

const mid = { x: (steps[0]!.box.x + steps.at(-1)!.box.x + 240) / 2, y: steps[0]!.box.y + 30 }
const camera: CameraKey[] = [
	{ at: 0, x: center(steps[0]!.box).x + 60, y: mid.y, zoom: 2.1 },
	...steps.slice(1).map((step, i) => ({ at: step.reveal + 8, x: step.box.x + 40, y: mid.y, zoom: 1.9 - i * 0.03 })),
	{ at: s(cue.receipt - 1.3), x: mid.x, y: mid.y - 30, zoom: 0.62 },
	{ at: s(cue.receipt - 0.2), x: mid.x, y: mid.y - 30, zoom: 0.62 },
	{ at: s(cue.runStart), x: center(steps[0]!.box).x + 300, y: mid.y + 20, zoom: 1.6 },
	...steps.slice(2).map(step => ({ at: step.run.start, x: Math.min(step.box.x + 160, steps.at(-2)!.box.x + 60), y: mid.y + 20, zoom: 1.6 })),
	{ at: s(cue.runDone - 0.4), x: steps.at(-2)!.box.x + 60, y: mid.y + 20, zoom: 1.6 },
	{ at: s(cue.runDone), x: steps.at(-2)!.box.x + 60, y: mid.y + 20, zoom: 1.45 },
]

const crop = (b: Box, image: string, size: { width: number, height: number }, dx = 0, dy = 0) => ({
	position: 'absolute' as const,
	left: b.x,
	top: b.y,
	width: b.w,
	height: b.h,
	backgroundImage: `url(${staticFile(`captures/${image}.png`)})`,
	backgroundSize: `${size.width}px ${size.height}px`,
	backgroundPosition: `${-(b.x + dx)}px ${-(b.y + dy)}px`,
})

/** Area a step owns on the canvas: its node and the edge coming into it. */
function area(i: number): Box {
	const b = steps[i]!.box
	const left = i === 0 ? b.x - 30 : steps[i - 1]!.box.x + steps[i - 1]!.box.w + 4
	return { x: left, y: b.y - 24, w: b.x + b.w + 14 - left, h: b.h + 44 }
}

function Result({ text, x, y, start }: { text: string, x: number, y: number, start: number }) {
	const frame = useCurrentFrame()
	const p = progress(frame, start, 14)
	if (p <= 0) return null
	return (
		<div style={{ position: 'absolute', left: x, top: y, opacity: p, transform: `translateY(${(1 - p) * -8}px)`, padding: '5px 10px', borderRadius: 7, background: 'rgba(163,148,233,0.12)', border: '1px solid rgba(163,148,233,0.35)', color: '#d9d2ff', fontFamily: font.sans, fontSize: 15, fontWeight: 500, whiteSpace: 'nowrap' }}>
			{text}
		</div>
	)
}

function Running({ b, start, end }: { b: Box, start: number, end: number }) {
	const frame = useCurrentFrame()
	if (frame < start - 2 || frame > end + 14) return null
	const on = visible(frame, start, end + 12, 4, 12)
	const pulse = 0.5 + 0.5 * Math.sin((frame - start) / 3)
	const done = progress(frame, end, 10)
	return (
		<div style={{ position: 'absolute', left: b.x - 4, top: b.y - 4, width: b.w + 8, height: b.h + 8, borderRadius: 10, opacity: on, border: `2px solid ${done > 0 ? color.success : color.mark}`, boxShadow: `0 0 ${18 + pulse * 22}px rgba(163,148,233,${0.35 * (1 - done)}), 0 0 30px rgba(74,222,128,${0.3 * done * (1 - done)})` }} />
	)
}

function Canvas() {
	const frame = useCurrentFrame()
	return (
		<div style={{ position: 'absolute', left: 0, top: 0, width: canvas.width, height: canvas.height, filter: 'brightness(1.18) contrast(1.04)', WebkitMaskImage: 'linear-gradient(to right, transparent, #000 6%, #000 94%, transparent), linear-gradient(to bottom, transparent, #000 20%, #000 80%, transparent)', WebkitMaskComposite: 'source-in' }}>
			<Img src={staticFile('captures/workflow-canvas.png')} style={{ position: 'absolute', inset: 0, width: canvas.width, height: canvas.height }} />
			{steps.map((step, i) => {
				const a = area(i)
				const wipe = progress(frame, step.reveal, 10, ease.inOut)
				if (wipe >= 1) return null
				return <div key={step.id} style={{ ...crop(a, 'workflow-canvas', canvas, 0, -EMPTY), clipPath: `inset(0 0 0 ${wipe * 100}%)` }} />
			})}
			{steps.map((step, i) => {
				const o = progress(frame, step.run.end - 2, 8)
				return o > 0 ? <div key={step.id} style={{ ...crop(area(i), 'workflow-canvas-run', runCanvas, offset.x, offset.y), opacity: o }} /> : null
			})}
			{steps.map(step => <Running key={step.id} b={step.box} start={step.run.start} end={step.run.end} />)}
			{steps.map(step => results[step.id] ? <Result key={step.id} text={results[step.id]!} x={step.box.x + 2} y={step.box.y + step.box.h + 16} start={step.run.end} /> : null)}
		</div>
	)
}

/** The receipt photo dropped onto the trigger, shown at the run's start. */
function Incoming() {
	const frame = useCurrentFrame()
	const start = s(cue.receipt)
	const land = s(cue.runStart)
	if (frame < start || frame > land + 12) return null
	const p = progress(frame, start, land - start, ease.inOut)
	const trigger = center(steps[0]!.box)
	const x = -700 + (trigger.x - 20 + 700) * p
	const y = trigger.y - 260 + 200 * p
	return (
		<div style={{ position: 'absolute', left: x, top: y, opacity: 1 - progress(frame, land, 10), transform: `scale(${1.6 - 1.2 * p}) rotate(${-8 + 8 * p}deg)`, transformOrigin: '50% 50%' }}>
			<div style={{ width: 120, borderRadius: 10, overflow: 'hidden', background: color.surface, border: `1px solid ${color.border}`, boxShadow: '0 20px 50px rgba(0,0,0,0.5)' }}>
				<Img src={staticFile('media/receipt-photo.jpg')} style={{ width: 120, height: 150, objectFit: 'cover', display: 'block' }} />
				<div style={{ padding: '6px 8px', fontFamily: font.sans, fontSize: 12, color: color.text }}>IMG_2041.jpg</div>
			</div>
		</div>
	)
}

function Overview() {
	const frame = useCurrentFrame()
	const o = visible(frame, s(cue.receipt - 1.1), s(cue.runStart), 12, 10)
	return (
		<div style={{ position: 'absolute', left: 128, top: 110, opacity: o, color: color.text }}>
			<div style={{ ...type.kicker, color: color.muted }}>Workflow · File uploaded</div>
			<div style={{ ...type.title, marginTop: 8 }}>Extract receipt details</div>
		</div>
	)
}

const organized: CameraKey[] = [
	{ at: s(cue.organized), ...center(box('workflow-organized', 'receipt')), zoom: 1.7 },
	{ at: s(cue.organized + 0.5), ...center(box('workflow-organized', 'receipt')), zoom: 1.55 },
	{ at: s(cue.organized + 1.6), x: 1180, y: 860, zoom: 1.3 },
	{ at: s(cue.templates - 0.2), x: 1160, y: 860, zoom: 1.26 },
]

const catalog: CameraKey[] = [
	{ at: s(cue.templates), x: 1000, y: 430, zoom: 0.98 },
	{ at: s(cue.integrations), x: 1060, y: 470, zoom: 1.12 },
	{ at: s(cue.integrations) + 1, x: 960, y: 540, zoom: 1.0 },
	{ at: s(58), ...center(box('connections-picker', 'dialog')), zoom: 1.28 },
]

export function Workflow() {
	const frame = useCurrentFrame()
	const organizedAt = s(cue.organized)
	const templatesAt = s(cue.templates)
	const integrationsAt = s(cue.integrations)
	const flash = visible(frame, organizedAt - 4, organizedAt + 6, 4, 10)
	return (
		<Stage>
			{frame < organizedAt + 4 && (
				<AbsoluteFill style={{ opacity: 1 - progress(frame, organizedAt - 2, 6) }}>
					<Camera keys={camera}>
						<Canvas />
						<Incoming />
					</Camera>
					<Overview />
				</AbsoluteFill>
			)}
			{frame >= organizedAt - 2 && frame < templatesAt + 4 && (
				<AbsoluteFill style={{ opacity: Math.min(progress(frame, organizedAt - 2, 6), 1 - progress(frame, templatesAt - 2, 6)) }}>
					<Camera keys={organized}>
						<AppWindow>
							<Shot name="workflow-organized" />
							<Highlight box={box('workflow-organized', 'receipt')} start={organizedAt + 4} end={organizedAt + f(1.4)} pad={3} radius={12} />
							<Highlight box={box('workflow-organized', 'tags')} start={organizedAt + f(1.5)} end={templatesAt - 4} pad={8} />
							<Highlight box={{ ...box('workflow-organized', 'fields'), h: 230 }} start={organizedAt + f(1.7)} end={templatesAt - 4} pad={6} />
						</AppWindow>
					</Camera>
					<Caption lines={['Upload once.', 'Let your workflows', 'handle the rest.']} start={s(cue.workflowLine)} end={templatesAt - 8} stagger={20} side="left" />
				</AbsoluteFill>
			)}
			{frame >= templatesAt - 2 && (
				<AbsoluteFill style={{ opacity: progress(frame, templatesAt - 2, 8) }}>
					<Camera keys={catalog}>
						<AppWindow>
							<ShotTrack shots={[{ at: 0, name: 'templates' }, { at: integrationsAt - 3, name: 'connections-picker' }]} fade={8} />
						</AppWindow>
					</Camera>
					<Caption lines={['Start from a template.']} start={templatesAt + 6} end={integrationsAt - 6} />
					<Caption lines={['Connect what you already run.']} start={integrationsAt + 6} end={s(57.8)} />
				</AbsoluteFill>
			)}
			<AbsoluteFill style={{ background: color.mark, opacity: flash * 0.12, mixBlendMode: 'screen' }} />
		</Stage>
	)
}
