export interface PasteLanguage {
	value: string
	/** Null for plain text, whose label is translated. */
	label: string | null
	extension: string
	/** Other extensions a typed name can end in to pick this language. */
	aliases?: string[]
}

/** The languages share pages highlight; extensions and names match backend Sharing/CodeLanguages.cs, which a backend test checks. */
export const pasteLanguages: PasteLanguage[] = [
	{ value: 'text', label: null, extension: '.txt' },
	{ value: 'markdown', label: 'Markdown', extension: '.md', aliases: ['.markdown', '.mdx'] },
	{ value: 'bash', label: 'Shell', extension: '.sh', aliases: ['.bash', '.zsh', '.fish', '.env'] },
	{ value: 'c', label: 'C / C++', extension: '.cpp', aliases: ['.c', '.h', '.cc', '.cxx', '.hpp', '.hh'] },
	{ value: 'csharp', label: 'C#', extension: '.cs', aliases: ['.csx'] },
	{ value: 'css', label: 'CSS', extension: '.css', aliases: ['.scss', '.less'] },
	{ value: 'diff', label: 'Diff', extension: '.diff', aliases: ['.patch'] },
	{ value: 'dockerfile', label: 'Dockerfile', extension: '.dockerfile' },
	{ value: 'go', label: 'Go', extension: '.go' },
	{ value: 'html', label: 'HTML / XML', extension: '.html', aliases: ['.htm', '.xml', '.svg', '.xaml', '.csproj', '.vue', '.svelte', '.plist'] },
	{ value: 'java', label: 'Java / Kotlin', extension: '.java', aliases: ['.kt', '.kts', '.scala', '.groovy', '.gradle', '.dart'] },
	{ value: 'javascript', label: 'JavaScript', extension: '.js', aliases: ['.mjs', '.cjs', '.jsx'] },
	{ value: 'json', label: 'JSON', extension: '.json', aliases: ['.jsonc', '.json5', '.geojson', '.webmanifest', '.ipynb'] },
	{ value: 'lua', label: 'Lua', extension: '.lua' },
	{ value: 'php', label: 'PHP', extension: '.php' },
	{ value: 'powershell', label: 'PowerShell', extension: '.ps1', aliases: ['.psm1', '.psd1'] },
	{ value: 'python', label: 'Python', extension: '.py', aliases: ['.pyw', '.pyi'] },
	{ value: 'ruby', label: 'Ruby', extension: '.rb', aliases: ['.rake', '.gemspec'] },
	{ value: 'rust', label: 'Rust', extension: '.rs' },
	{ value: 'sql', label: 'SQL', extension: '.sql' },
	{ value: 'swift', label: 'Swift', extension: '.swift' },
	{ value: 'toml', label: 'TOML / INI', extension: '.toml', aliases: ['.ini', '.cfg', '.conf', '.properties'] },
	{ value: 'typescript', label: 'TypeScript', extension: '.ts', aliases: ['.tsx', '.mts', '.cts'] },
	{ value: 'yaml', label: 'YAML', extension: '.yaml', aliases: ['.yml'] },
]

/** Whole file names with a language whatever their extension, matched without case. */
export const pasteFileNames: Record<string, string> = {
	'dockerfile': 'dockerfile',
	'containerfile': 'dockerfile',
	'makefile': 'bash',
	'.bashrc': 'bash',
	'.zshrc': 'bash',
	'.profile': 'bash',
	'.gitconfig': 'toml',
	'.editorconfig': 'toml',
}

const extensionPattern = /\.[a-z0-9]{1,12}$/i

const byValue = (value: string | undefined) => value ? pasteLanguages.find(l => l.value === value) ?? null : null

/** The language a typed file name picks, the same way share pages choose highlighting: whole names, then the extension, then Dockerfile.* names other than .txt. */
export function pasteLanguageOf(name: string): PasteLanguage | null {
	const base = name.trim().split(/[\\/]/).pop() ?? ''
	const lower = base.toLowerCase()
	const named = byValue(pasteFileNames[lower])
	if (named) return named
	const extension = base.match(extensionPattern)?.[0].toLowerCase()
	const byExtension = extension ? pasteLanguages.find(l => l.extension === extension || l.aliases?.includes(extension)) ?? null : null
	if (byExtension) return byExtension
	return lower.startsWith('dockerfile.') && extension !== '.txt' ? byValue('dockerfile') : null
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
	const named = pasteLanguageOf(trimmed)
	if (named?.value === language.value) return trimmed
	const extension = trimmed.match(extensionPattern)?.[0]
	if (!extension) return `${trimmed}${language.extension}`
	const stem = trimmed.slice(0, -extension.length)
	if (named) return stem ? `${stem}${language.extension}` : `${trimmed}${language.extension}`
	return language.value === 'text' ? trimmed : `${trimmed}${language.extension}`
}

export function pasteFile(text: string, name: string, language: PasteLanguage, now = new Date()) {
	return new File([text], pasteFileName(name, language, now), { type: 'text/plain' })
}
