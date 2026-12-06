const shebangs: [RegExp, string][] = [
	[/^#!.*\b(ba|z|da|k)?sh\b/, 'bash'],
	[/^#!.*\bpython/, 'python'],
	[/^#!.*\b(node|deno|bun)\b/, 'javascript'],
	[/^#!.*\bruby\b/, 'ruby'],
	[/^#!.*\bpwsh\b/, 'powershell'],
	[/^#!.*\blua\b/, 'lua'],
]

const count = (text: string, pattern: RegExp) => text.match(pattern)?.length ?? 0

const maxJsonLength = 2_000_000

function isJson(text: string) {
	if (!/^[[{]/.test(text) || text.length > maxJsonLength) return false
	try {
		JSON.parse(text)
		return true
	}
	catch {
		return false
	}
}

type Clue = RegExp | ((text: string) => boolean)

/** Checked in order: a language matches when every clue of one of its sets is found. Each set looks for something only that language writes, so a miss means plain text. */
const rules: [language: string, sets: Clue[][]][] = [
	['php', [[/^<\?php\b/]]],
	['diff', [[/^(diff --git |Index: |--- \S.*\n\+\+\+ \S)/m], [/^@@ -\d+(,\d+)? \+\d+(,\d+)? @@/m]]],
	['html', [[/^<(!doctype html|html|\?xml|svg|[a-z][\w-]*(\s[^>]*)?>)/i, /<\/[a-z][\w-]*>\s*$|\/>\s*$/i]]],
	['dockerfile', [[/^FROM\s+\S+/m, /^(RUN|COPY|CMD|ENTRYPOINT|WORKDIR|ENV|EXPOSE)\s/m]]],
	['markdown', [[/^#{1,6} \S/m, /^(\s*[-*] |\d+\. |```|> |\[[^\]]+\]\()|\[[^\]]+\]\(\S+\)|\*\*\S/m], [/^```\w*$/m, /^[^`\s]/m]]],
	['php', [[/<\?php\b/]]],
	['go', [[/^package \w+\s*$/m, /^(func |import |type \w+ struct)/m]]],
	['rust', [[/\b(fn \w+\s*(<[^>]*>)?\(|impl\b|let mut |use \w+(::\w+)+;|pub (fn|struct|enum) )/, /(->|::|let |&self|\bmatch\b)/]]],
	['c', [[/^#include\s*[<"]/m], [/\bint main\s*\(/], [/\bstd::\w+/]]],
	['csharp', [[/^using System(\.\w+)*;/m], [/^namespace [\w.]+\s*[;{]?\s*$/m, /\b(public|private|internal)\b/], [/\bConsole\.Write(Line)?\(/], [/\basync Task\b/]]],
	['java', [[/^package [\w.]+;\s*$/m], [/^import java\./m], [/\bSystem\.out\.print/], [/\bpublic static void main\(/], [/^\s*fun \w+\(.*\)/m, /\bval \w+/]]],
	['swift', [[/^import (SwiftUI|UIKit|Foundation)\s*$/m], [/\bfunc \w+\(.*\)\s*(->|\{)/, /\b(guard let|let \w+: |var \w+: )/]]],
	['python', [[/^\s*(def \w+\(.*\)\s*(->.*)?:\s*$|class \w+(\(.*\))?:\s*$|from [\w.]+ import |import \w+(\.\w+)*\s*$|if __name__ == )/m], [/^\s*print\(.*\)\s*$/m, t => !/;\s*$/m.test(t)]]],
	['ruby', [[/^\s*def \w+[!?]?(\(.*\))?\s*$/m, /^\s*end\s*$/m], [/^\s*require ['"]\w/m, /\bputs\b|\bdo \|/]]],
	['lua', [[/^\s*local \w+(\s*=|\s*$)|^\s*local function /m, /^\s*end\s*$/m]]],
	['powershell', [[/\b(Get|Set|New|Remove|Write|Invoke|Start|Stop|Import|Test)-[A-Z]\w+/], [/^\s*param\s*\(/im], [/\[CmdletBinding\(/]]],
	['sql', [[/^\s*(SELECT\b[\s\S]+\bFROM\b|INSERT INTO\b|UPDATE \w+ SET\b|DELETE FROM\b|CREATE (TABLE|INDEX|VIEW)\b|ALTER TABLE\b|WITH \w+ AS \()/im]]],
	['typescript', [[/\b(interface \w+\s*(<[^>]*>)?\s*(extends [\w<>, ]+)?\{|type \w+(<[^>]*>)? = |as const\b|: (string|number|boolean|unknown|void)\b[^:]*[=,;){])/]]],
	['javascript', [[/^\s*(import .+ from ['"]|export (default |const |function |class )|const \w+ = |let \w+ = |function \w*\(|console\.log\(|module\.exports|require\(['"])/m], [/=>\s*\{/, /;\s*$/m]]],
	['css', [[/^[^{}\n;]+\{\s*$/m, /^\s+[\w-]+\s*:\s*[^;\n]+;\s*$/m], [/^[^{}\n;]+\{\s*[\w-]+\s*:\s*[^;]+;[^{}]*\}/m]]],
	['bash', [[/^\s*(sudo |apt(-get)? |export \w+=|echo |if \[\[? |for \w+ in |fi\s*$|docker( compose)? |git |cd |curl |wget |npm |pnpm |chmod |mkdir |systemctl |set -e)/m]]],
	['toml', [[/^\[[\w.\- "]+\]\s*$/m, /^\s*[\w.\-"]+\s*=\s*\S/m]]],
	['yaml', [[t => count(t, /^\s*(- )?[\w.\-"]+:(\s|$)/gm) >= 2, /^[\w.\-"]+:\s*$|^\s+- \S|^---\s*$/m, t => !/[;{}]\s*$/m.test(t)]]],
	['markdown', [[/^#{1,6} \S/m], [/^\s*[-*] \[[ x]\] |\[[^\]]+\]\(https?:\/\/[^)]+\)/m]]],
]

const found = (clue: Clue, text: string) => typeof clue === 'function' ? clue(text) : clue.test(text)

const sampleLength = 20_000

/** The language pasted text is written in, when it shows clearly; null otherwise. */
export function detectPasteLanguage(text: string): string | null {
	const sample = text.slice(0, sampleLength).replace(/\r\n?/g, '\n').trim()
	if (!sample) return null
	if (isJson(text.trim())) return 'json'
	const firstLine = sample.split('\n', 1)[0]!
	for (const [pattern, language] of shebangs) {
		if (pattern.test(firstLine)) return language
	}
	return rules.find(([, sets]) => sets.some(set => set.every(clue => found(clue, sample))))?.[0] ?? null
}
