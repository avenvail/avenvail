import { describe, expect, it } from 'vitest'

const samples: [string, string][] = [
	['bash', '#!/usr/bin/env bash\nset -e\nmake build\n'],
	['bash', 'sudo apt update\nsudo apt install -y curl\n'],
	['python', 'def greet(name):\n    return f"Hello, {name}!"\n'],
	['python', 'import os\n\nprint(os.getcwd())\n'],
	['json', '{\n  "name": "avenvail",\n  "private": true\n}\n'],
	['json', '[1, 2, 3]'],
	['yaml', 'services:\n  app:\n    image: ghcr.io/avenvail/avenvail\n    ports:\n      - "8080:8080"\n'],
	['toml', '[package]\nname = "demo"\nversion = "0.1.0"\n'],
	['html', '<!doctype html>\n<html><body><p>Hi</p></body></html>'],
	['html', '<svg viewBox="0 0 10 10"><path d="M0 0h10"/></svg>'],
	['php', '<?php\necho "hi";\n'],
	['diff', 'diff --git a/a.txt b/a.txt\n--- a/a.txt\n+++ b/a.txt\n@@ -1 +1 @@\n-old\n+new\n'],
	['dockerfile', 'FROM node:24-alpine\nWORKDIR /app\nCOPY . .\nRUN pnpm install\n'],
	['markdown', '# Release notes\n\n- Pastes\n- [Docs](https://docs.avenvail.dev)\n'],
	['markdown', 'Some notes\n\n```sh\nls\n```\n'],
	['go', 'package main\n\nimport "fmt"\n\nfunc main() {\n\tfmt.Println("hi")\n}\n'],
	['rust', 'fn main() {\n    let mut total = 0;\n    println!("{}", total);\n}\n'],
	['c', '#include <stdio.h>\n\nint main(void) {\n  return 0;\n}\n'],
	['csharp', 'using System;\n\nConsole.WriteLine("hi");\n'],
	['java', 'public class Main {\n  public static void main(String[] args) {\n    System.out.println("hi");\n  }\n}\n'],
	['swift', 'import SwiftUI\n\nstruct ContentView: View {}\n'],
	['ruby', 'def greet(name)\n  puts "Hello #{name}"\nend\n'],
	['lua', 'local count = 0\nfor i = 1, 10 do\n  count = count + i\nend\n'],
	['powershell', '$files = Get-ChildItem -Path .\nWrite-Host $files.Count\n'],
	['sql', 'SELECT id, name\nFROM users\nWHERE active = 1;\n'],
	['typescript', 'interface User {\n  id: string\n}\nexport const users: User[] = []\n'],
	['javascript', 'import { ref } from \'vue\'\nconst count = ref(0)\n'],
	['css', '.button {\n  color: red;\n  padding: 4px;\n}\n'],
]

describe('detectPasteLanguage', () => {
	it.each(samples)('detects %s', (language, text) => {
		expect(detectPasteLanguage(text)).toBe(language)
	})

	it('leaves prose and short notes as plain text', () => {
		expect(detectPasteLanguage('')).toBeNull()
		expect(detectPasteLanguage('   \n ')).toBeNull()
		expect(detectPasteLanguage('Remember to buy milk.\nCall the dentist at 3.')).toBeNull()
		expect(detectPasteLanguage('Meeting notes: the plan is fine.')).toBeNull()
		expect(detectPasteLanguage('{ not json')).toBeNull()
		expect(detectPasteLanguage('Name: Brendan\nDate: Sunday\nTopic: pastes')).toBeNull()
	})

	it('only detects languages the share page highlights', () => {
		const known = new Set(pasteLanguages.map(l => l.value))
		for (const [language] of samples) expect(known.has(language)).toBe(true)
	})
})
