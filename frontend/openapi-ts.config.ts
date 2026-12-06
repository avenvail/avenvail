import { defineConfig } from '@hey-api/openapi-ts'

export default defineConfig({
	input: 'app/api/openapi.json',
	output: 'app/api/generated',
	plugins: [
		'@hey-api/typescript',
		{ name: '@hey-api/client-ofetch', runtimeConfigPath: './app/api/client', throwOnError: true },
		'@hey-api/sdk',
		'msw',
	],
})
