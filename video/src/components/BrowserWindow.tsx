import type { ReactNode } from 'react'
import { font } from '../tokens'

export const CHROME = 52

/** A plain light browser frame for the pages a recipient sees. The address is the link the app created. */
export function BrowserWindow({ url, width = 1280, height = 800, children }: { url: string, width?: number, height?: number, children: ReactNode }) {
	const { origin, path } = (() => {
		const u = new URL(url)
		return { origin: u.host, path: u.pathname }
	})()
	return (
		<div style={{ position: 'absolute', left: 0, top: 0, width, height: height + CHROME, borderRadius: 16, overflow: 'hidden', background: '#f6f6f8', boxShadow: '0 50px 140px rgba(0,0,0,0.55), 0 0 0 1px rgba(255,255,255,0.12)' }}>
			<div style={{ height: CHROME, display: 'flex', alignItems: 'center', gap: 18, padding: '0 18px', background: '#ececf0', borderBottom: '1px solid #dcdce2' }}>
				<div style={{ display: 'flex', gap: 8 }}>
					{['#ff5f57', '#febc2e', '#28c840'].map(c => <div key={c} style={{ width: 12, height: 12, borderRadius: 6, background: c }} />)}
				</div>
				<div style={{ flex: 1, height: 32, borderRadius: 9, background: '#fff', border: '1px solid #dcdce2', display: 'flex', alignItems: 'center', gap: 8, padding: '0 12px', fontFamily: font.sans, fontSize: 15, color: '#52525b', overflow: 'hidden', whiteSpace: 'nowrap' }}>
					<svg width="12" height="14" viewBox="0 0 12 14"><rect x="1" y="6" width="10" height="7" rx="1.5" fill="#71717a" /><path d="M3.5 6V4.5a2.5 2.5 0 0 1 5 0V6" stroke="#71717a" strokeWidth="1.4" fill="none" /></svg>
					<span style={{ color: '#18181b' }}>{origin}</span>
					<span>{path}</span>
				</div>
			</div>
			<div style={{ position: 'relative', width, height }}>{children}</div>
		</div>
	)
}
