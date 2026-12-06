export interface PasteLanguage {
	value: string
	/** Null for plain text, whose label is translated. */
	label: string | null
	extension: string
	/** Other extensions a typed name can end in to pick this language. */
	aliases?: string[]
}

/** The languages share pages highlight; keep in step with backend Sharing/CodeLanguages.cs. */
export const pasteLanguages: PasteLanguage[] = [
	{ value: 'text', label: null, extension: '.txt' },
	{ value: 'markdown', label: 'Markdown', extension: '.md', aliases: ['.markdown', '.mdx'] },
	{ value: 'bash', label: 'Shell', extension: '.sh', aliases: ['.bash', '.zsh'] },
	{ value: 'c', label: 'C / C++', extension: '.cpp', aliases: ['.c', '.h', '.cc', '.hpp'] },
	{ value: 'csharp', label: 'C#', extension: '.cs' },
	{ value: 'css', label: 'CSS', extension: '.css', aliases: ['.scss', '.less'] },
	{ value: 'diff', label: 'Diff', extension: '.diff', aliases: ['.patch'] },
	{ value: 'dockerfile', label: 'Dockerfile', extension: '.dockerfile' },
	{ value: 'go', label: 'Go', extension: '.go' },
	{ value: 'html', label: 'HTML / XML', extension: '.html', aliases: ['.htm', '.xml', '.svg', '.vue'] },
	{ value: 'java', label: 'Java / Kotlin', extension: '.java', aliases: ['.kt', '.kts', '.scala'] },
	{ value: 'javascript', label: 'JavaScript', extension: '.js', aliases: ['.mjs', '.cjs', '.jsx'] },
	{ value: 'json', label: 'JSON', extension: '.json', aliases: ['.jsonc'] },
	{ value: 'lua', label: 'Lua', extension: '.lua' },
	{ value: 'php', label: 'PHP', extension: '.php' },
	{ value: 'powershell', label: 'PowerShell', extension: '.ps1', aliases: ['.psm1'] },
	{ value: 'python', label: 'Python', extension: '.py' },
	{ value: 'ruby', label: 'Ruby', extension: '.rb' },
	{ value: 'rust', label: 'Rust', extension: '.rs' },
	{ value: 'sql', label: 'SQL', extension: '.sql' },
	{ value: 'swift', label: 'Swift', extension: '.swift' },
	{ value: 'toml', label: 'TOML / INI', extension: '.toml', aliases: ['.ini', '.conf', '.cfg'] },
	{ value: 'typescript', label: 'TypeScript', extension: '.ts', aliases: ['.tsx', '.mts'] },
	{ value: 'yaml', label: 'YAML', extension: '.yaml', aliases: ['.yml'] },
]

const extensionPattern = /\.[a-z0-9]{1,12}$/i

/** The language a typed file name already picks, if it has a known extension. */
export function pasteLanguageOf(name: string): PasteLanguage | null {
	const extension = name.trim().match(extensionPattern)?.[0].toLowerCase()
	return extension ? pasteLanguages.find(l => l.extension === extension || l.aliases?.includes(extension)) ?? null : null
}

function stamp(now: Date) {
	const pad = (n: number) => String(n).padStart(2, '0')
	return `${now.getFullYear()}${pad(now.getMonth() + 1)}${pad(now.getDate())}-${pad(now.getHours())}${pad(now.getMinutes())}${pad(now.getSeconds())}`
}

/**
 * The name to save a paste under. The language decides the extension, so the share page highlights what the editor showed:
 * an extension of another language is replaced, an unknown one gets the language's extension added (plain text keeps it).
 */
export function pasteFileName(name: string, language: PasteLanguage, now = new Date()) {
	const trimmed = name.trim()
	if (!trimmed) return `paste-${stamp(now)}${language.extension}`
	const extension = trimmed.match(extensionPattern)?.[0]
	if (!extension) return `${trimmed}${language.extension}`
	const named = pasteLanguageOf(trimmed)
	if (named?.value === language.value) return trimmed
	if (named) return `${trimmed.slice(0, -extension.length)}${language.extension}`
	return language.value === 'text' ? trimmed : `${trimmed}${language.extension}`
}

export function pasteFile(text: string, name: string, language: PasteLanguage, now = new Date()) {
	return new File([text], pasteFileName(name, language, now), { type: 'text/plain' })
}
