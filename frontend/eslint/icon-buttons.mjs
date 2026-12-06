function attribute(element, name) {
	return element.startTag.attributes.find(a => a.directive
		? a.key.name.name === 'bind' && a.key.argument?.name === name
		: a.key.name === name)
}

function isSlotTemplate(child, names) {
	return child.type === 'VElement' && child.rawName === 'template'
		&& child.startTag.attributes.some(a => a.directive && a.key.name.name === 'slot' && names.includes(a.key.argument?.name))
}

function hasContent(element) {
	return element.children.some(child => child.type === 'VText'
		? child.value.trim() !== ''
		: !isSlotTemplate(child, ['leading', 'trailing']))
}

function hidesOnSmallScreens(element) {
	return element.children.some(child => child.type === 'VElement'
		&& /(^|\s)hidden(\s|$)/.test(attribute(child, 'class')?.value?.value ?? ''))
}

const rule = {
	meta: {
		type: 'problem',
		docs: { description: 'Icon-only buttons need a tooltip and an accessible name' },
		messages: {
			iconOnly: 'Use <AppIconButton :label="t(...)"> for icon-only buttons so they get a tooltip and an accessible name.',
			collapsingLabel: 'This button\'s text is hidden on small screens, so give it an aria-label.',
		},
		schema: [],
	},
	create(context) {
		return context.sourceCode.parserServices.defineTemplateBodyVisitor?.({
			'VElement[rawName="UButton"]'(element) {
				if (!attribute(element, 'icon') || attribute(element, 'label')) return
				if (!hasContent(element)) context.report({ node: element.startTag, messageId: 'iconOnly' })
				else if (hidesOnSmallScreens(element) && !attribute(element, 'aria-label')) context.report({ node: element.startTag, messageId: 'collapsingLabel' })
			},
		}) ?? {}
	},
}

export default { rules: { 'icon-buttons': rule } }
