// Synthesizes the soundtrack from src/timing.json so every hit lands on a scene cue. Writes public/music/score.wav,
// then public/music/score.mp3 when ffmpeg is installed. Deterministic: the same timing gives the same file.
import { execFileSync } from 'node:child_process'
import { mkdirSync, readFileSync, writeFileSync } from 'node:fs'
import { dirname, join } from 'node:path'
import { fileURLToPath } from 'node:url'

const root = join(dirname(fileURLToPath(import.meta.url)), '..')
const timing = JSON.parse(readFileSync(join(root, 'src/timing.json'), 'utf8'))
const { cues, scenes } = timing
const SR = 48000
const LENGTH = timing.duration
const N = Math.ceil(SR * LENGTH)
const BEAT = 60 / timing.bpm
const BAR = BEAT * 4

let seed = 1
const rand = () => {
	seed = (seed * 1664525 + 1013904223) >>> 0
	return seed / 4294967296
}
const midi = m => 440 * 2 ** ((m - 69) / 12)
const clamp = (x, a, b) => Math.min(b, Math.max(a, x))
const lerp = (a, b, x) => a + (b - a) * clamp(x, 0, 1)
const ramp = (t, points) => {
	if (t <= points[0][0]) return points[0][1]
	for (let i = 1; i < points.length; i++) {
		const [t1, v1] = points[i]
		const [t0, v0] = points[i - 1]
		if (t <= t1) return lerp(v0, v1, (t - t0) / (t1 - t0))
	}
	return points.at(-1)[1]
}

function bus() {
	return [new Float32Array(N), new Float32Array(N)]
}
const dry = bus()
const pads = bus()
const reverbSend = bus()
const delaySend = bus()

class Lowpass {
	constructor() {
		this.ic1 = 0
		this.ic2 = 0
	}

	run(x, cutoff, q) {
		const g = Math.tan(Math.PI * clamp(cutoff, 20, SR * 0.45) / SR)
		const k = 1 / q
		const a1 = 1 / (1 + g * (g + k))
		const v1 = a1 * this.ic1 + g * a1 * (x - this.ic2)
		const v2 = this.ic2 + g * v1
		this.ic1 = 2 * v1 - this.ic1
		this.ic2 = 2 * v2 - this.ic2
		return { low: v2, band: v1, high: x - k * v1 - v2 }
	}
}

function saw(phase, dt) {
	let v = 2 * phase - 1
	if (phase < dt) {
		const t = phase / dt
		v -= t + t - t * t - 1
	}
	else if (phase > 1 - dt) {
		const t = (phase - 1) / dt
		v -= t * t + t + t + 1
	}
	return v
}

function envelope(t, dur, a, d, s, r) {
	if (t < 0) return 0
	if (t < a) return t / a
	if (t < a + d) return 1 - (1 - s) * ((t - a) / d)
	if (t < dur) return s
	const rt = t - dur
	return rt < r ? s * (1 - rt / r) : 0
}

function add(target, i, l, r) {
	if (i >= 0 && i < N) {
		target[0][i] += l
		target[1][i] += r
	}
}

// Detuned saw voice through a resonant lowpass. cutoff is a function of absolute time.
function synth({ start, dur, note, gain, cutoff, q = 0.8, attack = 0.01, decay = 0.2, sustain = 0.7, release = 0.3, detune = [-0.08, 0, 0.08], pan = 0, target = dry, send = 0, delay = 0, sub = 0 }) {
	const freq = midi(note)
	const s0 = Math.floor(start * SR)
	const len = Math.floor((dur + release) * SR)
	const phases = detune.map(() => rand())
	const filters = [new Lowpass(), new Lowpass()]
	let subPhase = 0
	let cut = cutoff(start)
	for (let n = 0; n < len; n++) {
		const t = n / SR
		if ((n & 31) === 0) cut = cutoff(start + t)
		const env = envelope(t, dur, attack, decay, sustain, release)
		if (env <= 0 && t > attack) continue
		let l = 0
		let r = 0
		detune.forEach((d, i) => {
			const f = freq * 2 ** (d / 12)
			const dt = f / SR
			phases[i] = (phases[i] + dt) % 1
			const v = saw(phases[i], dt)
			const p = detune.length > 1 ? i / (detune.length - 1) * 2 - 1 : 0
			l += v * (1 - p * 0.5)
			r += v * (1 + p * 0.5)
		})
		l /= detune.length
		r /= detune.length
		if (sub) {
			subPhase = (subPhase + freq / 2 / SR) % 1
			const sv = Math.sin(2 * Math.PI * subPhase) * sub
			l += sv
			r += sv
		}
		const ol = filters[0].run(l, cut, q).low * env * gain * (1 - pan)
		const or = filters[1].run(r, cut, q).low * env * gain * (1 + pan)
		const i = s0 + n
		add(target, i, ol, or)
		if (send) add(reverbSend, i, ol * send, or * send)
		if (delay) add(delaySend, i, ol * delay, or * delay)
	}
}

// Bell-like tone (sine plus inharmonic partials) for workflow steps and small accents.
function bell({ start, note, gain, decay = 1.2, pan = 0, send = 0.4, delay = 0.25 }) {
	const f = midi(note)
	const partials = [[1, 1, 1], [2.0, 0.35, 0.6], [2.76, 0.25, 0.35], [5.4, 0.1, 0.2]]
	const s0 = Math.floor(start * SR)
	const len = Math.floor(decay * 4 * SR)
	for (let n = 0; n < len; n++) {
		const t = n / SR
		let v = 0
		for (const [ratio, amp, dk] of partials) v += Math.sin(2 * Math.PI * f * ratio * t) * amp * Math.exp(-t / (decay * dk))
		v *= gain * Math.min(1, t / 0.002)
		const i = s0 + n
		add(dry, i, v * (1 - pan), v * (1 + pan))
		add(reverbSend, i, v * send, v * send)
		add(delaySend, i, v * delay * (1 - pan), v * delay * (1 + pan))
	}
}

// Soft piano-like pluck: decaying harmonics with a gentle hammer.
function pluck({ start, note, gain, decay = 2.5, send = 0.5 }) {
	const f = midi(note)
	const s0 = Math.floor(start * SR)
	const len = Math.floor(decay * 3 * SR)
	for (let n = 0; n < len; n++) {
		const t = n / SR
		let v = 0
		for (let h = 1; h <= 6; h++) v += Math.sin(2 * Math.PI * f * h * t * (1 + 0.0004 * h * h)) * Math.exp(-t * (0.6 + h * 0.9) / decay) / h ** 1.4
		v *= gain * Math.min(1, t / 0.004)
		const i = s0 + n
		add(dry, i, v * 0.9, v)
		add(reverbSend, i, v * send, v * send)
	}
}

const kicks = []
function kick(start, gain = 0.9) {
	kicks.push(start)
	const s0 = Math.floor(start * SR)
	const len = Math.floor(0.5 * SR)
	let phase = 0
	for (let n = 0; n < len; n++) {
		const t = n / SR
		const f = 44 + 110 * Math.exp(-t / 0.035)
		phase += f / SR
		let v = Math.sin(2 * Math.PI * phase) * Math.exp(-t / 0.28)
		v += (rand() * 2 - 1) * Math.exp(-t / 0.003) * 0.25
		v = Math.tanh(v * 1.6) * gain
		add(dry, s0 + n, v, v)
	}
}

function noiseHit({ start, gain, decay, cutoff, highpass = 0, pan = 0, send = 0.1, bursts = [0] }) {
	const s0 = Math.floor(start * SR)
	const len = Math.floor((decay * 6 + bursts.at(-1)) * SR)
	const lp = new Lowpass()
	const hp = new Lowpass()
	for (let n = 0; n < len; n++) {
		const t = n / SR
		let env = 0
		for (const b of bursts) if (t >= b) env = Math.max(env, Math.exp(-(t - b) / decay))
		let v = (rand() * 2 - 1) * env
		v = lp.run(v, cutoff, 0.7).low
		if (highpass) v = hp.run(v, highpass, 0.7).high
		v *= gain
		add(dry, s0 + n, v * (1 - pan), v * (1 + pan))
		add(reverbSend, s0 + n, v * send, v * send)
	}
}

const hat = (start, gain, open = false) => noiseHit({ start, gain, decay: open ? 0.09 : 0.025, cutoff: 14000, highpass: 7000, pan: (rand() - 0.5) * 0.4, send: 0.05 })
const clap = start => noiseHit({ start, gain: 0.5, decay: 0.05, cutoff: 3500, highpass: 900, send: 0.35, bursts: [0, 0.011, 0.022] })

function impact(start, gain = 1, tail = 2.5) {
	const s0 = Math.floor(start * SR)
	const len = Math.floor(tail * 1.5 * SR)
	const lp = new Lowpass()
	let phase = 0
	for (let n = 0; n < len; n++) {
		const t = n / SR
		phase += (32 + 60 * Math.exp(-t / 0.12)) / SR
		const boom = Math.sin(2 * Math.PI * phase) * Math.exp(-t / (tail * 0.35))
		const air = lp.run((rand() * 2 - 1), 2500 * Math.exp(-t / 0.4) + 200, 0.6).low * Math.exp(-t / (tail * 0.25)) * 0.6
		const v = Math.tanh((boom + air) * 1.4) * gain
		add(dry, s0 + n, v, v)
		add(reverbSend, s0 + n, air * gain * 0.8, air * gain * 0.8)
	}
}

function riser(start, end, gain = 0.35) {
	const s0 = Math.floor(start * SR)
	const len = Math.floor((end - start) * SR)
	const bp = [new Lowpass(), new Lowpass()]
	for (let n = 0; n < len; n++) {
		const x = n / len
		const cutoff = 250 * (24 ** x)
		const env = x ** 2.2 * gain
		const l = bp[0].run(rand() * 2 - 1, cutoff, 3).band * env
		const r = bp[1].run(rand() * 2 - 1, cutoff * 1.03, 3).band * env
		add(dry, s0 + n, l, r)
		add(reverbSend, s0 + n, l * 0.6, r * 0.6)
	}
}

// Harmony: one chord per bar, D minor colour, resolving to D major on the closing logo.
const progression = [
	{ root: 38, tones: [50, 53, 57, 62] }, // Dm
	{ root: 34, tones: [50, 53, 58, 62] }, // Bb
	{ root: 41, tones: [53, 57, 60, 65] }, // F
	{ root: 36, tones: [52, 55, 60, 64] }, // C
]
const chordAt = t => progression[Math.floor(t / BAR) % progression.length]
const final = { root: 38, tones: [50, 54, 57, 62, 64] } // Dadd9 (major)
const [, closingEnd] = scenes.closing
const closingLogo = cues.closingLogo

// Pads ------------------------------------------------------------------------------------------------------------------------
const padCutoff = t => ramp(t, [[0, 280], [9.5, 900], [10, 1100], [18, 1500], [32, 2600], [58, 2200], [68, 1200], [78, 1500], [closingLogo, 3200], [closingEnd, 900]])
const padGain = t => ramp(t, [[0, 0.0], [1.5, 0.08], [9.5, 0.16], [10, 0.2], [32, 0.17], [68, 0.22], [78, 0.2], [closingLogo, 0.24], [closingEnd - 3, 0.18]])
for (let bar = 0; bar * BAR < closingLogo; bar++) {
	const t = bar * BAR
	const chord = t < scenes.intro[0] ? progression[0] : chordAt(t)
	for (const note of chord.tones.slice(0, 3)) synth({ start: t, dur: BAR, note, gain: padGain(t), cutoff: padCutoff, q: 0.9, attack: t === 0 ? 1.5 : 0.4, decay: 0.5, sustain: 0.9, release: 1.2, target: pads, send: 0.45 })
}
for (const note of final.tones) synth({ start: closingLogo, dur: closingEnd - closingLogo - 3, note, gain: 0.2, cutoff: padCutoff, attack: 0.08, decay: 1, sustain: 0.85, release: 3, target: pads, send: 0.6 })
for (const note of [26, 38]) synth({ start: closingLogo, dur: closingEnd - closingLogo - 4, note, gain: 0.22, cutoff: () => 300, detune: [0], attack: 0.02, decay: 1, sustain: 0.7, release: 3, sub: 0.6 })

// Problem scene: a low drone, and a tick for every file that lands, building tension.
synth({ start: 0, dur: scenes.problem[1] - 0.6, note: 26, gain: 0.1, cutoff: t => ramp(t, [[0, 120], [9, 420]]), detune: [-0.05, 0.05], attack: 2, decay: 1, sustain: 1, release: 0.6, sub: 0.6 })
cues.problemDrops.forEach((t, i) => {
	const note = [81, 77, 74, 76, 72, 79][i % 6] + (i % 2 ? 0 : 12)
	bell({ start: t, note, gain: 0.035 + i * 0.002, decay: 0.35, pan: (rand() - 0.5) * 1.2, send: 0.3, delay: 0.1 })
})
riser(cues.problemClear - 0.5, cues.logo, 0.28)

// Arpeggio ---------------------------------------------------------------------------------------------------------------------
const arpCutoff = t => ramp(t, [[10, 700], [18, 1400], [31.5, 3200], [32, 4200], [49, 5200], [58, 2600], [68, 1500]])
const arpGain = t => ramp(t, [[10, 0.05], [18, 0.07], [32, 0.085], [58, 0.07], [67.5, 0.05]])
const pattern = [0, 1, 2, 3, 2, 1, 2, 3]
for (let t = cues.logo + BAR / 2; t < scenes.ownership[0] - 0.1; t += BEAT / 2) {
	if (t > 30.9 && t < 32) continue
	const step = Math.round(t / (BEAT / 2))
	const tones = chordAt(t).tones
	const note = tones[pattern[step % pattern.length]] + 12
	synth({ start: t, dur: BEAT / 2 * 0.6, note, gain: arpGain(t), cutoff: arpCutoff, q: 1.4, attack: 0.004, decay: 0.12, sustain: 0.25, release: 0.12, detune: [-0.06, 0.06], send: 0.25, delay: 0.35 })
}

// Bass -------------------------------------------------------------------------------------------------------------------------
for (let t = scenes.library[0]; t < scenes.ownership[0] - 0.5; t += BEAT / 2) {
	const inBeat = Math.round(t / (BEAT / 2)) % 2
	const groove = t >= scenes.workflow[0]
	if (!groove && inBeat) continue
	if (t > 30.9 && t < 32) continue
	const root = chordAt(t).root
	synth({ start: t, dur: groove ? BEAT / 2 * 0.8 : BEAT * 0.9, note: root, gain: groove ? 0.24 : 0.2, cutoff: tt => 220 + 900 * Math.exp(-(tt - t) / 0.08) * (groove ? 1 : 0.5), q: 1.1, attack: 0.004, decay: 0.15, sustain: 0.6, release: 0.08, detune: [-0.05, 0.05], sub: 0.7 })
}

// Drums ------------------------------------------------------------------------------------------------------------------------
for (let t = scenes.library[0]; t < scenes.workflow[0] - 2; t += BEAT * 2) kick(t, 0.7)
for (let t = 22; t < scenes.workflow[0] - 2; t += BEAT) hat(t + BEAT / 2, 0.08)
for (let t = scenes.workflow[0]; t < scenes.sharing[1] - 2; t += BEAT) {
	if (t > cues.runDone - 1 && t < cues.runDone) continue
	kick(t, 0.85)
	hat(t + BEAT / 2, 0.13, true)
	if (t < scenes.sharing[0]) {
		hat(t + BEAT / 4, 0.045)
		hat(t + BEAT * 3 / 4, 0.045)
	}
	if (t >= cues.canvas + BAR * 2 && t < scenes.sharing[0] && Math.round(t / BEAT) % 2 === 1) clap(t)
}

// Workflow run: one bell per step, rising through the chord.
let stepTime = cues.runStart
const stepNotes = [69, 72, 74, 76, 77, 79, 81, 84, 86, 88]
cues.runBeats.forEach((beats, i) => {
	bell({ start: stepTime, note: stepNotes[i], gain: 0.09, decay: 0.9, pan: (i % 2 ? 0.25 : -0.25), send: 0.35, delay: 0.3 })
	stepTime += beats * BEAT
})

// Ownership: kick drops out, a pluck per phrase over the held harmony.
cues.ownershipPhrases.forEach((t, i) => {
	pluck({ start: t, note: [62, 65, 69, 74][i], gain: 0.16 })
	pluck({ start: t, note: [50, 46, 53, 48][i], gain: 0.09 })
})
pluck({ start: cues.control, note: 69, gain: 0.12 })
pluck({ start: cues.closingLogo, note: 74, gain: 0.16, decay: 4 })
pluck({ start: cues.closingLogo, note: 78, gain: 0.1, decay: 4 })
pluck({ start: cues.endCard, note: 81, gain: 0.09, decay: 4 })

// Transitions ------------------------------------------------------------------------------------------------------------------
impact(cues.logo, 0.55, 3)
riser(29.5, cues.canvas, 0.3)
impact(cues.canvas, 0.75, 2.5)
riser(cues.runDone - 2.5, cues.runDone, 0.22)
impact(cues.runDone, 0.85, 3)
impact(scenes.sharing[0], 0.35, 1.5)
impact(scenes.ownership[0], 0.4, 3)
riser(closingLogo - 3, closingLogo, 0.3)
impact(closingLogo, 0.9, 4)

// Sidechain the pads against the kick, then mix ------------------------------------------------------------------------------
kicks.sort((a, b) => a - b)
let k = 0
for (let i = 0; i < N; i++) {
	const t = i / SR
	while (k + 1 < kicks.length && kicks[k + 1] <= t) k++
	const since = kicks.length && kicks[k] <= t ? t - kicks[k] : 10
	const duck = 1 - 0.55 * Math.exp(-since / 0.11)
	dry[0][i] += pads[0][i] * duck
	dry[1][i] += pads[1][i] * duck
	reverbSend[0][i] += pads[0][i] * duck * 0.4
	reverbSend[1][i] += pads[1][i] * duck * 0.4
}

function freeverb(input, spread) {
	const scale = SR / 44100
	const combs = [1116, 1188, 1277, 1356, 1422, 1491, 1557, 1617].map(d => ({ buf: new Float32Array(Math.round((d + spread) * scale)), i: 0, store: 0 }))
	const allpasses = [556, 441, 341, 225].map(d => ({ buf: new Float32Array(Math.round((d + spread) * scale)), i: 0 }))
	const out = new Float32Array(N)
	const feedback = 0.86
	const damp = 0.35
	for (let n = 0; n < N; n++) {
		const x = input[n] * 0.015
		let y = 0
		for (const c of combs) {
			const o = c.buf[c.i]
			c.store = o * (1 - damp) + c.store * damp
			c.buf[c.i] = x + c.store * feedback
			c.i = (c.i + 1) % c.buf.length
			y += o
		}
		for (const a of allpasses) {
			const b = a.buf[a.i]
			a.buf[a.i] = y + b * 0.5
			a.i = (a.i + 1) % a.buf.length
			y = b - y
		}
		out[n] = y
	}
	return out
}

const wetL = freeverb(reverbSend[0], 0)
const wetR = freeverb(reverbSend[1], 23)

const delaySamples = Math.round(BEAT * 0.75 * SR)
const delayL = new Float32Array(N)
const delayR = new Float32Array(N)
const tone = [new Lowpass(), new Lowpass()]
for (let n = 0; n < N; n++) {
	const fl = n >= delaySamples ? delayR[n - delaySamples] : 0
	const fr = n >= delaySamples ? delayL[n - delaySamples] : 0
	delayL[n] = tone[0].run(delaySend[0][n] + fr * 0.38, 3500, 0.7).low
	delayR[n] = tone[1].run(fl * 0.38, 3500, 0.7).low
}

const master = [new Float32Array(N), new Float32Array(N)]
const hp = [new Lowpass(), new Lowpass()]
for (let n = 0; n < N; n++) {
	const t = n / SR
	const fade = Math.min(1, t / 0.3) * Math.min(1, (LENGTH - t) / 3)
	const wet = [wetL[n], wetR[n]]
	const del = [delayL[n], delayR[n]]
	for (let c = 0; c < 2; c++) {
		const x = dry[c][n] + wet[c] * 0.9 + del[c] * 0.6
		master[c][n] = Math.tanh(hp[c].run(x, 28, 0.7).high * 1.1) * fade
	}
}

let peak = 0
for (const ch of master) for (const v of ch) peak = Math.max(peak, Math.abs(v))
const gain = 10 ** (-1 / 20) / peak

const data = Buffer.alloc(44 + N * 4)
data.write('RIFF', 0)
data.writeUInt32LE(36 + N * 4, 4)
data.write('WAVEfmt ', 8)
data.writeUInt32LE(16, 16)
data.writeUInt16LE(1, 20)
data.writeUInt16LE(2, 22)
data.writeUInt32LE(SR, 24)
data.writeUInt32LE(SR * 4, 28)
data.writeUInt16LE(4, 32)
data.writeUInt16LE(16, 34)
data.write('data', 36)
data.writeUInt32LE(N * 4, 40)
for (let n = 0; n < N; n++) {
	data.writeInt16LE(Math.round(clamp(master[0][n] * gain, -1, 1) * 32767), 44 + n * 4)
	data.writeInt16LE(Math.round(clamp(master[1][n] * gain, -1, 1) * 32767), 46 + n * 4)
}

const outDir = join(root, 'public/music')
mkdirSync(outDir, { recursive: true })
const wav = join(outDir, 'score.wav')
writeFileSync(wav, data)
try {
	execFileSync('ffmpeg', ['-y', '-loglevel', 'error', '-i', wav, '-codec:a', 'libmp3lame', '-b:a', '256k', join(outDir, 'score.mp3')])
	console.log('Wrote public/music/score.wav and score.mp3')
}
catch {
	console.log('Wrote public/music/score.wav (install ffmpeg to also write score.mp3)')
}
