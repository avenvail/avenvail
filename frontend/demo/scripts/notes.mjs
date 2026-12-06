// Text files for the demo library. Everything here is invented.

export const notes = [
	{
		name: 'Packing list - Quebec.md',
		mimeType: 'text/markdown',
		tags: ['travel', 'quebec'],
		status: 'Done',
		text: `# Packing list, Quebec in December

## Clothes
- Wool socks (4 pairs)
- Thermal layers
- Waterproof boots, broken in
- Scarf, hat, the good gloves

## Documents
- Passport
- Hotel confirmation for the Old Town
- Train tickets Montreal to Quebec City

## Don't forget
- Phone charger and the travel adapter
- Camera battery, charged the night before
- French phrasebook for the market
`,
	},
	{
		name: 'Sourdough schedule.md',
		mimeType: 'text/markdown',
		tags: ['food'],
		text: `# Weekend sourdough

| When | Step |
| --- | --- |
| Fri 21:00 | Feed the starter, 1:5:5 |
| Sat 09:00 | Mix 450 g bread flour, 50 g rye, 360 g water. Rest 1 hour |
| Sat 10:00 | Add 100 g starter and 10 g salt |
| Sat 10:30 to 13:00 | Four sets of stretch and folds, 30 minutes apart |
| Sat 17:00 | Shape, banneton, fridge overnight |
| Sun 08:00 | Bake at 250 °C, 20 minutes lid on, 25 minutes lid off |

Notes: the kitchen was cold last time, so the bulk ferment needed an extra hour.
`,
	},
	{
		name: 'Kitchen renovation - quotes.md',
		mimeType: 'text/markdown',
		tags: ['home'],
		status: 'Waiting',
		text: `# Kitchen renovation quotes

- **Oak & Iron Joinery**: shelving and island top, 4,850. Can start in February.
- **Bright Spark Electrical**: move the outlet by the fridge, add pendant circuit, 620.
- **Riverton Tile Co.**: subway tile supply and fit, 1,940. Waiting for a revised quote without the backsplash corner.

Next: ask Bright Spark whether three pendants need a second switch.
`,
	},
	{
		name: 'planting-schedule.csv',
		mimeType: 'text/csv',
		tags: ['garden'],
		text: `crop,sow indoors,plant out,harvest
Tomatoes,2027-03-01,2027-05-20,2027-07-15
Leeks,2027-02-15,2027-05-01,2027-10-01
Climbing beans,,2027-05-25,2027-07-20
Garlic,,2026-10-20,2027-07-01
Potatoes,,2027-04-10,2027-07-10
`,
	},
	{
		name: 'debounce.ts',
		mimeType: 'text/plain',
		paste: true,
		text: `export function debounce<T extends (...args: never[]) => void>(fn: T, wait = 250) {
	let timer: ReturnType<typeof setTimeout> | undefined
	return (...args: Parameters<T>) => {
		clearTimeout(timer)
		timer = setTimeout(() => fn(...args), wait)
	}
}
`,
	},
	{
		name: 'compose.yml',
		mimeType: 'text/plain',
		paste: true,
		text: `services:
  avenvail:
    image: ghcr.io/avenvail/avenvail:latest
    restart: unless-stopped
    ports:
      - "8080:8080"
    environment:
      Avenvail__BaseUrl: https://files.example.com
    volumes:
      - avenvail-data:/data

volumes:
  avenvail-data:
`,
	},
	{
		name: 'Book club - December.txt',
		mimeType: 'text/plain',
		tags: ['books'],
		status: 'To do',
		text: `Book club, December 9 at Priya's

Reading: "The Quiet Year" by an author none of us had heard of before Tomas brought it.
Bring: something sweet, and the borrowed copy back to Hana.
Next month's pick: vote in the group chat by the 20th.
`,
	},
]
