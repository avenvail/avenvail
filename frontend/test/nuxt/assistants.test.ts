import { describe, expect, it } from 'vitest'
import en from '~~/i18n/locales/en.json'
import { assistantScopeKey, assistantSetup } from '~/utils/assistants'

const url = 'https://files.example.com/mcp'
const token = 'avn_mcp_secret'

describe('assistantSetup', () => {
	it('builds the Claude Code command with the bearer header', () => {
		expect(assistantSetup('claudeCode', url, token)).toEqual({
			kind: 'command',
			text: 'claude mcp add --transport http avenvail https://files.example.com/mcp --header "Authorization: Bearer avn_mcp_secret"',
		})
	})

	it('builds the Cursor and VS Code config files', () => {
		const cursor = assistantSetup('cursor', url, token)
		expect(cursor.file).toBe('~/.cursor/mcp.json')
		expect(JSON.parse(cursor.text)).toEqual({ mcpServers: { avenvail: { url, headers: { Authorization: `Bearer ${token}` } } } })

		const vscode = assistantSetup('vscode', url, token)
		expect(vscode.file).toBe('.vscode/mcp.json')
		expect(JSON.parse(vscode.text)).toEqual({ servers: { avenvail: { type: 'http', url, headers: { Authorization: `Bearer ${token}` } } } })
	})

	it('gives other assistants the header to send', () => {
		expect(assistantSetup('other', url, token)).toEqual({ kind: 'header', text: 'Authorization: Bearer avn_mcp_secret' })
	})
})

describe('assistantScopeKey', () => {
	it('turns a scope into a translation key', () => {
		expect(assistantScopeKey('files:read')).toBe('filesRead')
		expect(assistantScopeKey('workflows:run')).toBe('workflowsRun')
		expect(assistantScopeKey('upload:create')).toBe('uploadCreate')
	})
})

describe('assistant scope labels', () => {
	it('names and explains every scope a token can have', () => {
		const scopes = en.assistants.scopes as Record<string, { label?: string, description?: string }>
		for (const scope of ['files:read', 'files:write', 'files:trash', 'shares:create', 'upload:create', 'workflows:run']) {
			expect(scopes[assistantScopeKey(scope)]?.label, scope).toBeTruthy()
			expect(scopes[assistantScopeKey(scope)]?.description, scope).toBeTruthy()
		}
	})
})
