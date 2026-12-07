import { Easing } from 'remotion'
import '@fontsource-variable/inter'
import '@fontsource-variable/jetbrains-mono'

export const color = {
	stage: '#09090c',
	app: '#101014',
	surface: '#16161b',
	raised: '#1c1c22',
	border: 'rgba(255, 255, 255, 0.08)',
	text: '#fafafa',
	muted: '#a1a1aa',
	subtle: '#71717a',
	mark: '#a394e9',
	markLight: '#7560c5',
	success: '#4ade80',
}

export const font = {
	sans: '\'Inter Variable\', Inter, system-ui, sans-serif',
	mono: '\'JetBrains Mono Variable\', \'JetBrains Mono\', ui-monospace, monospace',
}

export const type = {
	display: { fontFamily: font.sans, fontWeight: 600, fontSize: 92, letterSpacing: '-0.035em', lineHeight: 1.04 },
	headline: { fontFamily: font.sans, fontWeight: 600, fontSize: 76, letterSpacing: '-0.03em', lineHeight: 1.08 },
	title: { fontFamily: font.sans, fontWeight: 550, fontSize: 44, letterSpacing: '-0.02em', lineHeight: 1.15 },
	body: { fontFamily: font.sans, fontWeight: 450, fontSize: 30, letterSpacing: '-0.01em', lineHeight: 1.35 },
	kicker: { fontFamily: font.sans, fontWeight: 500, fontSize: 24, letterSpacing: '0.01em', lineHeight: 1.2 },
} as const

export const ease = {
	out: Easing.bezier(0.16, 1, 0.3, 1),
	inOut: Easing.bezier(0.65, 0, 0.35, 1),
	camera: Easing.bezier(0.45, 0, 0.2, 1),
	in: Easing.bezier(0.5, 0, 0.75, 0),
}

export const size = { width: 1920, height: 1080 }
