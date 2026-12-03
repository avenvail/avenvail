// Converts between the JSON the server speaks and the binary WebAuthn browser API, for browsers without
// PublicKeyCredential.parse*OptionsFromJSON and toJSON().

type Json = Record<string, unknown>

function fromBase64Url(value: string): ArrayBuffer {
  const base64 = value.replace(/-/g, '+').replace(/_/g, '/').padEnd(Math.ceil(value.length / 4) * 4, '=')
  const binary = atob(base64)
  const bytes = new Uint8Array(binary.length)
  for (let i = 0; i < binary.length; i++) bytes[i] = binary.charCodeAt(i)
  return bytes.buffer
}

function toBase64Url(buffer: ArrayBuffer | null | undefined): string | undefined {
  if (!buffer) return undefined
  const bytes = new Uint8Array(buffer)
  let binary = ''
  for (const b of bytes) binary += String.fromCharCode(b)
  return btoa(binary).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '')
}

function descriptors(list: unknown): PublicKeyCredentialDescriptor[] | undefined {
  return (list as { id: string, type: 'public-key', transports?: AuthenticatorTransport[] }[] | undefined)
    ?.map(d => ({ ...d, id: fromBase64Url(d.id) }))
}

export function passkeysSupported(): boolean {
  return typeof window !== 'undefined' && 'PublicKeyCredential' in window && !!navigator.credentials
}

function credentialJson(credential: PublicKeyCredential): Json {
  const withJson = credential as PublicKeyCredential & { toJSON?: () => Json }
  if (typeof withJson.toJSON === 'function') return withJson.toJSON()
  const response = credential.response as AuthenticatorAttestationResponse & AuthenticatorAssertionResponse
  const json: Json = {
    clientDataJSON: toBase64Url(response.clientDataJSON),
  }
  if ('attestationObject' in response && response.attestationObject) {
    json.attestationObject = toBase64Url(response.attestationObject)
    json.transports = response.getTransports?.() ?? []
  }
  else {
    json.authenticatorData = toBase64Url(response.authenticatorData)
    json.signature = toBase64Url(response.signature)
    json.userHandle = toBase64Url(response.userHandle)
  }
  return {
    id: credential.id,
    rawId: toBase64Url(credential.rawId),
    type: credential.type,
    authenticatorAttachment: credential.authenticatorAttachment ?? undefined,
    clientExtensionResults: credential.getClientExtensionResults(),
    response: json,
  }
}

/** Runs navigator.credentials.create() with creation options JSON from the server. */
export async function createPasskey(options: Json): Promise<Json> {
  const publicKey = {
    ...options,
    challenge: fromBase64Url(options.challenge as string),
    user: { ...(options.user as Json), id: fromBase64Url((options.user as Json).id as string) },
    excludeCredentials: descriptors(options.excludeCredentials),
  } as unknown as PublicKeyCredentialCreationOptions
  const credential = await navigator.credentials.create({ publicKey }) as PublicKeyCredential | null
  if (!credential) throw new DOMException('No passkey was created.', 'NotAllowedError')
  return credentialJson(credential)
}

/** Runs navigator.credentials.get() with request options JSON from the server. */
export async function getPasskey(options: Json): Promise<Json> {
  const publicKey = {
    ...options,
    challenge: fromBase64Url(options.challenge as string),
    allowCredentials: descriptors(options.allowCredentials),
  } as unknown as PublicKeyCredentialRequestOptions
  const credential = await navigator.credentials.get({ publicKey }) as PublicKeyCredential | null
  if (!credential) throw new DOMException('No passkey was chosen.', 'NotAllowedError')
  return credentialJson(credential)
}

/** True when the person closed or canceled the browser's passkey prompt. */
export function passkeyCanceled(error: unknown): boolean {
  return error instanceof DOMException && (error.name === 'NotAllowedError' || error.name === 'AbortError')
}
