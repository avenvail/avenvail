import assert from 'node:assert/strict'
import { test } from 'node:test'
import { umamiScript } from '../../scripts/umami.ts'

test('umamiScript is off unless both settings are set', () => {
	assert.deepEqual(umamiScript({}, ['docs.avenvail.dev']), [])
	assert.deepEqual(umamiScript({ UMAMI_SCRIPT_URL: 'https://stats.example/script.js' }, ['docs.avenvail.dev']), [])
	assert.deepEqual(umamiScript({ UMAMI_WEBSITE_ID: 'abc' }, ['docs.avenvail.dev']), [])
	assert.deepEqual(umamiScript({ UMAMI_SCRIPT_URL: ' ', UMAMI_WEBSITE_ID: 'abc' }, ['docs.avenvail.dev']), [])
})

test('umamiScript only counts the production domains and honours Do Not Track', () => {
	assert.deepEqual(umamiScript({ UMAMI_SCRIPT_URL: 'https://stats.example/script.js', UMAMI_WEBSITE_ID: ' abc ' }, ['avenvail.dev']), [{
		'src': 'https://stats.example/script.js',
		'defer': true,
		'data-website-id': 'abc',
		'data-domains': 'avenvail.dev',
		'data-do-not-track': 'true',
	}])
})

test('umamiScript rejects a script URL that is not https', () => {
	assert.throws(() => umamiScript({ UMAMI_SCRIPT_URL: 'http://stats.example/script.js', UMAMI_WEBSITE_ID: 'abc' }, ['avenvail.dev']))
	assert.throws(() => umamiScript({ UMAMI_SCRIPT_URL: 'script.js', UMAMI_WEBSITE_ID: 'abc' }, ['avenvail.dev']))
})
