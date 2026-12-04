// Synthetic demo files, rendered from HTML. Every name, business and number here is invented.

const font = `font-family: Inter, 'Segoe UI', system-ui, sans-serif;`
const mono = `font-family: 'JetBrains Mono', 'Cascadia Code', Menlo, monospace;`

function receipt({ store, address, lines, date, time, card, paper = '#fbfaf6', tilt = 0 }) {
	const subtotal = lines.reduce((sum, [, , price]) => sum + price, 0)
	const tax = Math.round(subtotal * 0.0825 * 100) / 100
	const total = subtotal + tax
	const row = (left, right, bold = false) => `<div style="display:flex;justify-content:space-between;${bold ? 'font-weight:700;' : ''}"><span>${left}</span><span>${right}</span></div>`
	return `<body style="margin:0;background:#d9d5cc;display:grid;place-items:center;height:100vh">
	<div style="${mono}width:520px;background:${paper};padding:48px 40px;font-size:19px;line-height:1.55;color:#262626;transform:rotate(${tilt}deg);box-shadow:0 2px 10px rgba(0,0,0,.18)">
		<div style="text-align:center;font-size:28px;font-weight:700;letter-spacing:.06em">${store}</div>
		<div style="text-align:center;margin-bottom:24px">${address}</div>
		${lines.map(([qty, item, price]) => row(`${qty} ${item}`, price.toFixed(2))).join('')}
		<div style="border-top:2px dashed #888;margin:16px 0"></div>
		${row('Subtotal', subtotal.toFixed(2))}
		${row('Tax 8.25%', tax.toFixed(2))}
		${row('TOTAL', `$${total.toFixed(2)}`, true)}
		<div style="border-top:2px dashed #888;margin:16px 0"></div>
		${row(card, `$${total.toFixed(2)}`)}
		${row(date, time)}
		<div style="text-align:center;margin-top:28px">Thank you for visiting</div>
	</div></body>`
}

function window(title, body, { dark = false } = {}) {
	const bg = dark ? '#1b1d23' : '#ffffff'
	const fg = dark ? '#d8dbe2' : '#22252b'
	const bar = dark ? '#24262d' : '#f2f3f5'
	return `<body style="margin:0;${font}background:${bg};color:${fg};height:100vh;display:flex;flex-direction:column">
		<div style="height:40px;background:${bar};display:flex;align-items:center;padding:0 16px;font-size:14px;opacity:.85">${title}</div>
		<div style="flex:1;overflow:hidden">${body}</div></body>`
}

const terminal = window('build — zsh', `<pre style="${mono}margin:0;padding:24px;font-size:15px;line-height:1.6;color:#c9d1d9">
<span style="color:#8b949e">~/projects/garden-planner</span> $ pnpm build
<span style="color:#8b949e">vite v7.1.4 building for production...</span>
✓ 142 modules transformed.
dist/index.html                  0.46 kB │ gzip:  0.30 kB
dist/assets/index-4f2a9c.css    18.32 kB │ gzip:  4.10 kB
dist/assets/index-b81e07.js    212.77 kB │ gzip: 68.94 kB
<span style="color:#f0883e">warning</span> src/plots/Bed.vue: unused prop "season"
<span style="color:#f85149">error</span> src/plots/Planner.ts(48,9): Type 'string' is not assignable to type 'PlotSize'.
  <span style="color:#8b949e">46 │   const size = form.size</span>
  <span style="color:#8b949e">47 │   if (!size) return</span>
  <span style="color:#f85149">48 │   plot.size = size</span>
<span style="color:#8b949e">       ~~~~~~~~~</span>
Found 1 error. Build failed in 2.31s.
</pre>`, { dark: true })

const chart = window('Garden log — Harvest by month', `<div style="padding:36px 44px">
	<div style="font-size:26px;font-weight:650;margin-bottom:4px">Harvest by month</div>
	<div style="color:#6b7280;margin-bottom:28px;font-size:15px">Kilograms, 2026 season</div>
	<div style="display:flex;align-items:flex-end;gap:22px;height:380px;border-bottom:1px solid #e5e7eb;padding-bottom:4px">
		${[['Apr', 1.2], ['May', 3.4], ['Jun', 7.9], ['Jul', 12.6], ['Aug', 14.1], ['Sep', 9.8], ['Oct', 4.2]].map(([m, v]) => `<div style="flex:1;display:flex;flex-direction:column;align-items:center;gap:8px;height:100%;justify-content:flex-end"><span style="font-size:14px;color:#374151">${v}</span><div style="width:100%;height:${v * 24}px;background:#5b8c5a;border-radius:4px 4px 0 0"></div><span style="font-size:14px;color:#6b7280">${m}</span></div>`).join('')}
	</div></div>`)

const notes = window('Notes — Kitchen renovation', `<div style="padding:40px 56px;max-width:760px;font-size:17px;line-height:1.65">
	<div style="font-size:30px;font-weight:700;margin-bottom:6px">Kitchen renovation</div>
	<div style="color:#6b7280;margin-bottom:24px">Updated Nov 24</div>
	<div style="font-weight:650;margin:18px 0 6px">Decided</div>
	<ul style="margin:0;padding-left:22px"><li>Oak open shelving on the north wall</li><li>Matte white subway tile, 75 × 150 mm</li><li>Keep the existing window, replace the sill</li></ul>
	<div style="font-weight:650;margin:18px 0 6px">Still open</div>
	<ul style="margin:0;padding-left:22px"><li>Sink: single bowl or one and a half?</li><li>Pendant lights over the island: two or three</li><li>Quote for moving the outlet by the fridge</li></ul></div>`)

const calendar = window('Calendar — December 2026', `<div style="padding:28px 32px">
	<div style="font-size:24px;font-weight:650;margin-bottom:18px">December 2026</div>
	<div style="display:grid;grid-template-columns:repeat(7,1fr);gap:1px;background:#e5e7eb;border:1px solid #e5e7eb;font-size:13px">
		${['Mon', 'Tue', 'Wed', 'Thu', 'Fri', 'Sat', 'Sun'].map(d => `<div style="background:#f9fafb;padding:6px 8px;color:#6b7280">${d}</div>`).join('')}
		${Array.from({ length: 35 }, (_, i) => {
			const day = i
			const events = { 3: 'Dentist 9:30', 5: 'Plant garlic', 9: 'Book club', 12: 'Pick up tiles', 17: 'Choir rehearsal', 19: 'Market', 24: 'Family dinner' }
			return `<div style="background:#fff;height:84px;padding:6px 8px">${day > 0 && day <= 31 ? day : ''}${events[day] ? `<div style="margin-top:6px;background:#e8efe7;color:#2f5130;border-radius:4px;padding:2px 6px">${events[day]}</div>` : ''}</div>`
		}).join('')}
	</div></div>`)

const dialog = `<body style="margin:0;${font}background:#e9ebef;height:100vh;display:grid;place-items:center">
	<div style="width:460px;background:#fff;border-radius:10px;box-shadow:0 12px 40px rgba(0,0,0,.18);padding:26px 28px">
		<div style="font-size:18px;font-weight:650;margin-bottom:8px">Couldn't save “planting-schedule.csv”</div>
		<div style="font-size:15px;color:#4b5563;line-height:1.55">The disk “Garden backup” is full. Free up space or choose another location, then try again.</div>
		<div style="display:flex;justify-content:flex-end;gap:10px;margin-top:22px">
			<div style="padding:8px 14px;border:1px solid #d1d5db;border-radius:6px;font-size:14px">Choose location…</div>
			<div style="padding:8px 14px;background:#2563eb;color:#fff;border-radius:6px;font-size:14px">OK</div>
		</div></div></body>`

function poster({ bg, fg, accent, title, kicker, body, layout = 'left' }) {
	return `<body style="margin:0;background:${bg};color:${fg};height:100vh;${font};display:flex;flex-direction:column;justify-content:space-between;padding:64px;box-sizing:border-box;text-align:${layout}">
		<div style="font-size:22px;letter-spacing:.2em;text-transform:uppercase;color:${accent}">${kicker}</div>
		<div style="font-size:120px;line-height:.92;font-weight:800;letter-spacing:-.04em">${title}</div>
		<div style="font-size:24px;line-height:1.45;max-width:640px;${layout === 'center' ? 'margin:0 auto;' : ''}">${body}</div></body>`
}

const palette = `<body style="margin:0;${font};height:100vh;display:grid;grid-template-columns:repeat(5,1fr)">
	${[['#1f3a3d', 'Deep pine'], ['#3f6f68', 'Lichen'], ['#c9b48a', 'Dry grass'], ['#e8dcc4', 'Linen'], ['#b5553c', 'Clay']].map(([c, n], i) => `<div style="background:${c};color:${i > 1 && i < 4 ? '#1f2937' : '#fff'};display:flex;flex-direction:column;justify-content:flex-end;padding:28px;font-size:20px"><b>${n}</b><span style="${mono}font-size:16px;opacity:.8">${c.toUpperCase()}</span></div>`).join('')}</body>`

const specimen = `<body style="margin:0;background:#f4efe6;color:#1c1917;height:100vh;padding:60px;box-sizing:border-box;font-family:Georgia,serif">
	<div style="${font}font-size:18px;letter-spacing:.18em;text-transform:uppercase;color:#78716c">Type specimen · Serif display</div>
	<div style="font-size:220px;line-height:1;margin:30px 0 10px">Aa Gg</div>
	<div style="font-size:46px;line-height:1.2">Quiet rooms, slow mornings and the smell of fresh bread.</div>
	<div style="${font}font-size:20px;margin-top:40px;color:#57534e;columns:2;gap:40px;line-height:1.6">ABCDEFGHIJKLMNOPQRSTUVWXYZ abcdefghijklmnopqrstuvwxyz 0123456789 — Regular, Italic, Semibold and Bold. Generous apertures and a calm rhythm for long reading.</div></body>`

const label = `<body style="margin:0;background:#2c2a26;height:100vh;display:grid;place-items:center">
	<div style="width:520px;height:680px;background:#efe6d2;border-radius:14px;padding:44px;box-sizing:border-box;${font};color:#3a2e1e;display:flex;flex-direction:column;justify-content:space-between">
		<div style="font-size:16px;letter-spacing:.3em;text-transform:uppercase">Small batch · No. 14</div>
		<div><div style="font-size:78px;font-weight:800;line-height:.95;letter-spacing:-.03em">Smoked<br>Plum<br>Jam</div>
		<div style="margin-top:18px;font-size:19px">Plums, cane sugar, lemon, a little woodsmoke.</div></div>
		<div style="display:flex;justify-content:space-between;font-size:15px"><span>Net wt 250 g</span><span>Best before 06/2027</span></div></div></body>`

function documentPage(title, subtitle, sections) {
	return `<body style="margin:0;${font};color:#1f2937;padding:56px 64px;font-size:14px;line-height:1.6">
		<div style="font-size:12px;letter-spacing:.14em;text-transform:uppercase;color:#6b7280">${subtitle}</div>
		<h1 style="font-size:30px;margin:8px 0 24px">${title}</h1>
		${sections.map(([h, p]) => `<h2 style="font-size:16px;margin:22px 0 6px">${h}</h2><p style="margin:0">${p}</p>`).join('')}</body>`
}

export const samples = [
	{ name: 'Screenshot 2026-11-28 at 09.14.52.png', html: terminal, size: [1280, 800], tags: ['code'] },
	{ name: 'Screenshot 2026-11-29 at 18.40.07.png', html: chart, size: [1280, 800], tags: ['garden'] },
	{ name: 'Screenshot 2026-11-30 at 21.02.33.png', html: notes, size: [1280, 800], tags: ['home'] },
	{ name: 'Screenshot 2026-12-01 at 07.55.18.png', html: calendar, size: [1280, 800], tags: [] },
	{ name: 'Screenshot 2026-12-02 at 16.21.40.png', html: dialog, size: [1000, 640], tags: [] },
	{ name: 'receipt-hearth-bakery.png', folder: 'Receipts', html: receipt({ store: 'HEARTH BAKERY', address: '214 Linden Ave · Riverton', lines: [[1, 'Sourdough loaf', 7.5], [2, 'Cardamom bun', 8], [1, 'Oat flat white', 4.75]], date: '11/27/2026', time: '08:42', card: 'VISA ****', tilt: -1.2 }), size: [900, 1200], tags: ['receipts', 'food'], fields: { 'merchant': 'Hearth Bakery', 'receipt-date': '2026-11-27', 'total': 21.92 } },
	{ name: 'receipt-greenway-hardware.png', folder: 'Receipts', html: receipt({ store: 'GREENWAY HARDWARE', address: 'Store 31 · 9 Mill Road', lines: [[1, 'Raised bed corner kit', 34.99], [3, 'Potting mix 40L', 26.97], [1, 'Hand trowel', 12.49], [2, 'Twine 100m', 7.98]], date: '11/22/2026', time: '14:15', card: 'DEBIT ****', paper: '#f7f7f2', tilt: 0.8 }), size: [900, 1200], tags: ['receipts', 'garden'], fields: { 'merchant': 'Greenway Hardware', 'receipt-date': '2026-11-22', 'total': 89.23 } },
	{ name: 'receipt-north-street-market.png', folder: 'Receipts', html: receipt({ store: 'NORTH STREET MARKET', address: 'Saturday farmers market', lines: [[1, 'Honey 500g', 11], [2, 'Leeks', 5], [1, 'Goat cheese', 9.5]], date: '11/14/2026', time: '10:03', card: 'CASH', tilt: -0.4 }), size: [900, 1200], tags: ['receipts', 'food'], fields: { 'merchant': 'North Street Market', 'receipt-date': '2026-11-14', 'total': 27.6 } },
	{ name: 'poster-slow-living.png', folder: 'Design inspiration', html: poster({ bg: '#1f3a3d', fg: '#f1ece1', accent: '#c9b48a', kicker: 'Autumn issue', title: 'Slow<br>living', body: 'Seven homes built around light, wood and the rooms people actually use.' }), size: [1000, 1250], tags: ['inspiration', 'typography'] },
	{ name: 'palette-pine-and-clay.png', folder: 'Design inspiration', html: palette, size: [1400, 800], tags: ['inspiration', 'color'] },
	{ name: 'specimen-serif-display.png', folder: 'Design inspiration', html: specimen, size: [1200, 1000], tags: ['inspiration', 'typography'] },
	{ name: 'label-smoked-plum-jam.png', folder: 'Design inspiration', html: label, size: [900, 1000], tags: ['inspiration', 'packaging'] },
	{ name: 'poster-night-market.png', folder: 'Design inspiration', html: poster({ bg: '#f2e5d0', fg: '#2b2118', accent: '#b5553c', kicker: 'Fridays · 6 to 11 pm', title: 'Night<br>Market', body: 'Food stalls, records and a small stage by the river.', layout: 'center' }), size: [1000, 1250], tags: ['inspiration', 'typography'] },
	{ name: 'Garden plan 2027.pdf', folder: 'Documents', pdf: documentPage('Garden plan 2027', 'Allotment 14', [['Beds', 'Four raised beds on a three-year rotation: roots, legumes, brassicas, then a rest year with green manure.'], ['Order by January', 'Seed potatoes, onion sets, garlic for autumn, and climbing beans for the north fence.'], ['Water', 'Two new 200 litre butts on the shed. Drip line for the tomatoes on a timer.']]), tags: ['garden'] },
	{ name: 'Dishwasher manual.pdf', folder: 'Documents', pdf: documentPage('Model DW-45 user manual', 'Quick reference', [['Daily use', 'Scrape plates, load glasses on the top rack, and run Eco for everyday loads.'], ['Filters', 'Rinse the coarse filter weekly and the fine filter monthly under warm water.'], ['Error E4', 'Water in the base tray. Turn off the supply and check the inlet hose.']]), tags: ['home'] },
]
