import { AbsoluteFill, Img, staticFile, useCurrentFrame } from 'remotion'
import { Headline } from '../components/Headline'
import { keyframes, progress, seeded } from '../components/motion'
import { Stage } from '../components/Stage'
import { at, cue, f } from '../timing'
import { color, ease, font, size } from '../tokens'

type Item = { name: string, image?: string, kind?: string }

// Real-world names for the same kind of files the library later organizes. Images are the demo's public domain photos.
const items: Item[] = [
	{ name: 'IMG_4127.jpg', image: 'komos.webp' },
	{ name: 'scan0003.pdf', kind: 'PDF' },
	{ name: 'Screenshot 2026-11-03 at 21.14.08.png', image: 'screenshot-code.webp' },
	{ name: 'receipt (2).png', image: 'receipt-market.webp' },
	{ name: 'final_FINAL_v3.docx', kind: 'DOCX' },
	{ name: 'DSC00412.JPG', image: 'dordogne.webp' },
	{ name: 'download (7).pdf', kind: 'PDF' },
	{ name: 'IMG_2041.jpg', image: 'receipt-photo.jpg' },
	{ name: 'export (2).csv', kind: 'CSV' },
	{ name: 'WhatsApp Image 2026-10-12.jpeg', image: 'boat.webp' },
	{ name: 'Untitled-1.png', image: 'poster.webp' },
	{ name: 'notes-old.txt', kind: 'TXT' },
	{ name: 'IMG_3982.jpg', image: 'tea.webp' },
	{ name: 'Copy of budget.xlsx', kind: 'XLSX' },
	{ name: 'Screenshot 2026-11-29 at 08.02.51.png', image: 'screenshot-garden.webp' },
	{ name: 'invoice_8841.pdf', kind: 'PDF' },
	{ name: 'PXL_20261104_183301.jpg', image: 'bruges.webp' },
	{ name: 'receipt.png', image: 'receipt-hardware.webp' },
	{ name: 'New Document (4).md', kind: 'MD' },
	{ name: 'IMG_4131.jpg', image: 'frontenac.webp' },
	{ name: 'tax-stuff-2025.zip', kind: 'ZIP' },
	{ name: 'photo.jpg', image: 'butterfly.webp' },
	{ name: 'scan0004.pdf', kind: 'PDF' },
	{ name: 'misc.zip', kind: 'ZIP' },
]

const random = seeded(7)
const slots = items.map((_, i) => i).sort(() => random() - 0.5)
const placed = items.map((item, i) => {
	const slot = slots[i]!
	const col = slot % 6
	const row = Math.floor(slot / 6)
	return {
		...item,
		x: 150 + col * 300 + (random() - 0.5) * 160,
		y: 130 + row * 250 + (random() - 0.5) * 120,
		rotate: (random() - 0.5) * 22,
		scale: 0.86 + random() * 0.24,
		drift: (random() - 0.5) * 60,
		at: f(cue.problemDrops[i] ?? 7.6),
	}
})

function Card({ item }: { item: Item }) {
	return (
		<div style={{ width: 230, borderRadius: 12, background: color.surface, border: `1px solid ${color.border}`, boxShadow: '0 24px 60px rgba(0,0,0,0.5)', overflow: 'hidden' }}>
			<div style={{ height: 150, background: '#0e0e12', display: 'grid', placeItems: 'center', overflow: 'hidden' }}>
				{item.image
					? <Img src={staticFile(`media/${item.image}`)} style={{ width: '100%', height: '100%', objectFit: 'cover' }} />
					: (
							<div style={{ width: 64, height: 80, borderRadius: 6, background: '#24242b', position: 'relative', display: 'grid', placeItems: 'end center', paddingBottom: 10 }}>
								<div style={{ position: 'absolute', right: 0, top: 0, width: 18, height: 18, background: '#34343d', borderBottomLeftRadius: 4 }} />
								<span style={{ fontFamily: font.mono, fontSize: 13, fontWeight: 600, color: color.muted }}>{item.kind}</span>
							</div>
						)}
			</div>
			<div style={{ padding: '10px 12px', fontFamily: font.sans, fontSize: 15, color: color.text, whiteSpace: 'nowrap', overflow: 'hidden', textOverflow: 'ellipsis' }}>{item.name}</div>
		</div>
	)
}

export function Problem() {
	const frame = useCurrentFrame()
	const line = at('problem', cue.problemLine)
	const clear = at('problem', cue.problemClear)
	const push = keyframes(frame, [[0, 1], [clear, 1.07]], ease.inOut)
	const dim = progress(frame, line - 6, 30)
	return (
		<Stage>
			<AbsoluteFill style={{ transform: `scale(${push})` }}>
				{placed.map((item, i) => {
					const p = progress(frame, item.at, 22)
					const leave = progress(frame, clear + (i % 6) * 2, 30, ease.in)
					if (p <= 0) return null
					return (
						<div
							key={item.name}
							style={{
								position: 'absolute',
								left: item.x - 115,
								top: item.y - 95,
								opacity: p * (1 - leave) * (1 - dim * 0.68),
								filter: dim ? `blur(${dim * 3}px)` : undefined,
								transform: `translate(${leave * item.drift}px, ${(1 - p) * -40 + leave * 140}px) rotate(${item.rotate + leave * item.rotate}deg) scale(${item.scale * (1.15 - 0.15 * p)})`,
							}}
						>
							<Card item={item} />
						</div>
					)
				})}
			</AbsoluteFill>
			<AbsoluteFill style={{ display: 'grid', placeItems: 'center', width: size.width }}>
				<Headline lines={['Your files shouldn\'t', 'create more work.']} start={line} stagger={8} end={at('problem', 9.4)} style={{ fontSize: 96 }} />
			</AbsoluteFill>
		</Stage>
	)
}
