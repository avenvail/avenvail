const localNames = new Set(['localhost', 'host.docker.internal', 'host.containers.internal'])
const privateSuffixes = ['.local', '.lan', '.home', '.internal', '.home.arpa', '.localdomain']

function hostOf(address: string): string | null {
  try {
    return new URL(address).hostname.toLowerCase().replace(/^\[|\]$/g, '')
  }
  catch {
    return null
  }
}

function privateIPv4(host: string) {
  const parts = host.split('.').map(Number)
  if (parts.length !== 4 || parts.some(p => !Number.isInteger(p) || p < 0 || p > 255)) return null
  const [a, b] = parts as [number, number, number, number]
  if (a === 127 || a === 0) return 'local'
  if (a === 10 || (a === 172 && b >= 16 && b <= 31) || (a === 192 && b === 168) || (a === 169 && b === 254) || (a === 100 && b >= 64 && b <= 127)) return 'self-hosted'
  return 'public'
}

/** Where a connection's address points, so a hosted service set up through a generic adapter isn't called self-hosted. */
export function hostingFor(address: string | null | undefined, declared: ConnectionHosting | null | undefined): ConnectionHosting | null {
  const host = address ? hostOf(address) : null
  if (!host) return declared === 'hosted' || declared === 'gateway' ? declared : null
  if (localNames.has(host) || host.endsWith('.localhost') || host === '::1') return 'local'
  const v4 = privateIPv4(host)
  if (v4 === 'local') return 'local'
  if (v4 === 'self-hosted') return 'self-hosted'
  if (host.includes(':') && /^(fc|fd|fe80)/.test(host)) return 'self-hosted'
  if (!v4 && (!host.includes('.') || privateSuffixes.some(s => host.endsWith(s)))) return 'self-hosted'
  return declared === 'gateway' ? 'gateway' : 'hosted'
}
