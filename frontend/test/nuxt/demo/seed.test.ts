import { existsSync } from 'node:fs'
import { join } from 'node:path'
import Ajv2020 from 'ajv/dist/2020'
import { describe, expect, it } from 'vitest'
import openapi from '~/api/openapi.json'
import { templateCatalog } from '../../../demo/mock/templates'
import { snapshot } from './helpers'

// The demo answers the dashboard with these captured responses, so they must still match the API contract.
const ajv = new Ajv2020({ strict: false, validateFormats: false, allErrors: true })
// .NET writes nullable references as oneOf [null, X], which both match when X accepts null; anyOf means the same here.
const components = JSON.parse(JSON.stringify(openapi.components).replaceAll('"oneOf":', '"anyOf":'))
ajv.addSchema({ $id: 'openapi', components }, 'openapi')

function check(schema: string, values: unknown[]) {
	const validate = ajv.getSchema(`openapi#/components/schemas/${schema}`)!
	for (const value of values) {
		expect(validate(value) ? [] : validate.errors, schema).toEqual([])
	}
}

describe('demo seed', () => {
	it('matches the API contract', () => {
		check('InstanceInfo', [snapshot.instance])
		check('Me', [snapshot.me])
		check('FolderItem', snapshot.folders)
		check('TagItem', snapshot.tags)
		check('FieldItem', snapshot.fields)
		check('FileDetail', snapshot.files.map(f => f.detail))
		check('ShareListItem', snapshot.shares)
		check('UploadLinkItem', snapshot.uploadLinks)
		check('ShortLinkItem', snapshot.shortLinks)
		check('WorkflowDetail', snapshot.workflows.map(w => w.detail))
		check('WorkflowRunDetail', snapshot.workflows.flatMap(w => w.runs))
		check('ConnectionItem', snapshot.connections.map(c => c.detail))
		check('NodeItem', snapshot.catalog.nodes)
		check('TypesResponse', [snapshot.catalog.connectionTypes])
		check('TemplateItem', templateCatalog)
	})

	it('ships the bytes of every file', () => {
		const dir = join(process.cwd(), 'demo/public/demo-files')
		for (const { detail } of snapshot.files) {
			expect(existsSync(join(dir, detail.id)), detail.name).toBe(true)
			if (detail.thumbnailUrl) expect(existsSync(join(dir, `${detail.id}.thumbnail`)), detail.name).toBe(true)
		}
	})

	it('points connections only at placeholder hosts and holds no secrets', () => {
		for (const { detail } of snapshot.connections) {
			const text = JSON.stringify(detail)
			for (const [, host] of text.matchAll(/https?:\/\/([a-z0-9.-]+)/gi)) expect(host, detail.name).toMatch(/\.home\.arpa$/)
			for (const key of ['apiKey', 'password', 'token', 'secret']) {
				const value = (detail.settings as Record<string, unknown>)[key]
				if (value !== undefined) expect(value, `${detail.name} ${key}`).toEqual({ set: expect.any(Boolean) })
			}
		}
	})
})
