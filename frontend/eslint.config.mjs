import withNuxt from './.nuxt/eslint.config.mjs'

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
			'vue/no-mutating-props': 'warn',
			'vue/max-attributes-per-line': 'off',
		},
	},
)
