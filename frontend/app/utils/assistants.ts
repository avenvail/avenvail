export type AssistantClient = 'claudeCode' | 'cursor' | 'vscode' | 'other'

export const assistantClients: AssistantClient[] = ['claudeCode', 'cursor', 'vscode', 'other']

/** The server name assistants show for Avenvail's tools. */
export const assistantServerName = 'avenvail'

/** Setup for one assistant: a command to run, or JSON to add to a config file. */
export interface AssistantSetup {
	kind: 'command' | 'json' | 'header'
	text: string
	/** The file the JSON goes in, when there is one. */
	file?: string
}

export function assistantSetup(client: AssistantClient, url: string, token: string): AssistantSetup {
	const headers = { Authorization: `Bearer ${token}` }
	switch (client) {
		case 'claudeCode':
			return { kind: 'command', text: `claude mcp add --transport http ${assistantServerName} ${url} --header "Authorization: Bearer ${token}"` }
		case 'cursor':
			return { kind: 'json', file: '~/.cursor/mcp.json', text: JSON.stringify({ mcpServers: { [assistantServerName]: { url, headers } } }, null, 2) }
		case 'vscode':
			return { kind: 'json', file: '.vscode/mcp.json', text: JSON.stringify({ servers: { [assistantServerName]: { type: 'http', url, headers } } }, null, 2) }
		case 'other':
			return { kind: 'header', text: `Authorization: Bearer ${token}` }
	}
}

/** Translation keys for the scopes an assistant token can have. */
export function assistantScopeKey(scope: string) {
	return scope.replace(/:(\w)/, (_, c: string) => c.toUpperCase())
}
