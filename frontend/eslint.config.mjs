import withNuxt from './.nuxt/eslint.config.mjs'
import iconButtons from './eslint/icon-buttons.mjs'

export default withNuxt(
	{ ignores: ['app/api/generated/**', 'playwright-report/**', 'test-results/**'] },
	{
		files: ['**/*.{js,mjs,ts,vue}'],
		rules: {
			'vue/block-order': ['error', { order: ['template', 'script', 'style'] }],
			'@stylistic/max-statements-per-line': ['error', { max: 2 }],
			'no-empty': ['error', { allowEmptyCatch: true }],
			'vue/no-deprecated-filter': 'off',
			'vue/no-multiple-template-root': 'off',
			'@typescript-eslint/no-dynamic-delete': 'off',
			'vue/no-mutating-props': 'error',
			'vue/max-attributes-per-line': 'off',
		},
	},
	{
		files: ['app/**/*.vue', 'demo/**/*.vue'],
		ignores: ['app/components/app/IconButton.vue'],
		plugins: { avenvail: iconButtons },
		rules: { 'avenvail/icon-buttons': 'error' },
	},
	{
		// Pages of the demo layer: Nuxt only knows them as pages in a demo build.
		files: ['demo/app/pages/**/*.vue'],
		rules: { 'vue/multi-word-component-names': 'off' },
	},
	{
		files: ['app/**/*.{ts,vue}'],
		rules: {
			'no-restricted-syntax': ['error', {
				selector: 'CallExpression[callee.name=/^(\\$fetch|useFetch|useLazyFetch)$/], CallExpression[callee.object.name="$fetch"]',
				message: 'Call the API through the generated functions: import * as Api from \'~/api/generated\'.',
			}],
		},
	},
)
