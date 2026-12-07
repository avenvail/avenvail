const iconProps = ['icon', 'leading-icon', 'leadingIcon', 'trailing-icon', 'trailingIcon']
const iconElements = ['uicon', 'svg']

const normalize = name => name.replace(/-/g, '').toLowerCase()

function attribute(element, name) {
	return element.startTag.attributes.find(a => a.directive
		? a.key.name.name === 'bind' && a.key.argument?.type === 'VIdentifier' && a.key.argument.rawName === name
		: a.key.rawName === name)
}

function staticClass(element) {
	return attribute(element, 'class')?.value?.value ?? ''
}

function slotName(element) {
	const slot = element.startTag.attributes.find(a => a.directive && a.key.name.name === 'slot')
	return slot ? slot.key.argument?.name ?? 'default' : null
}

const isBlank = node => !node || (node.type === 'Literal' && (node.value === null || node.value === ''))
	|| (node.type === 'Identifier' && node.name === 'undefined')

function labelState(element) {
	const label = attribute(element, 'label')
	if (!label) return 'none'
	if (!label.directive) return label.value?.value.trim() ? 'always' : 'none'
	const expression = label.value?.expression
	if (isBlank(expression)) return 'none'
	if (expression?.type === 'ConditionalExpression' && (isBlank(expression.consequent) || isBlank(expression.alternate))) return 'sometimes'
	return 'always'
}

// Where the button's text shows: always, only from some breakpoint up, or only to screen readers.
function textVisibility(element, mode = 'visible', found = new Set()) {
	for (const child of element.children) {
		if (child.type === 'VText') {
			if (child.value.trim()) found.add(mode)
		}
		else if (child.type === 'VExpressionContainer') {
			found.add(mode)
		}
		else if (child.type === 'VElement') {
			const slot = child.rawName === 'template' ? slotName(child) : null
			if (slot === 'leading' || slot === 'trailing' || iconElements.includes(normalize(child.rawName))) continue
			const classes = staticClass(child).split(/\s+/)
			const childMode = classes.includes('sr-only') ? 'srOnly' : classes.includes('hidden') ? 'responsive' : mode
			if (child.rawName === 'img') found.add(childMode)
			textVisibility(child, childMode, found)
		}
	}
	return found
}

function containsIcon(element) {
	return element.children.some(child => child.type === 'VElement'
		&& (iconElements.includes(normalize(child.rawName)) || containsIcon(child)))
}

function hasTooltipAncestor(element) {
	for (let node = element.parent; node && node.type === 'VElement'; node = node.parent) {
		if (normalize(node.rawName) === 'utooltip') return true
	}
	return false
}

const rule = {
	meta: {
		type: 'problem',
		docs: { description: 'Icon-only buttons need a tooltip and an accessible name' },
		messages: {
			iconOnly: 'Use <AppIconButton :label="t(...)"> for icon-only buttons so they get a tooltip and an accessible name.',
			conditionalLabel: 'This button shows only its icon when the label is empty. Use <AppIconButton> for that state.',
			collapsingLabel: 'This button\'s text is hidden on small screens, so give it an aria-label.',
			nativeIconOnly: 'This button shows only an icon. Give it an aria-label and wrap it in <UTooltip>, or use <AppIconButton>.',
		},
		schema: [],
	},
	create(context) {
		return context.sourceCode.parserServices.defineTemplateBodyVisitor?.({
			VElement(element) {
				const name = normalize(element.rawName)
				if (name === 'button') {
					const text = textVisibility(element)
					if (!text.has('visible') && !text.has('responsive') && (!attribute(element, 'aria-label') || !hasTooltipAncestor(element))) {
						context.report({ node: element.startTag, messageId: 'nativeIconOnly' })
					}
					return
				}
				if (name !== 'ubutton' || !(iconProps.some(p => attribute(element, p)) || containsIcon(element))) return
				const label = labelState(element)
				if (label === 'always') return
				const text = textVisibility(element)
				if (text.has('visible')) return
				if (text.has('responsive')) {
					if (!attribute(element, 'aria-label')) context.report({ node: element.startTag, messageId: 'collapsingLabel' })
					return
				}
				context.report({ node: element.startTag, messageId: label === 'sometimes' ? 'conditionalLabel' : 'iconOnly' })
			},
		}) ?? {}
	},
}

export default { rules: { 'icon-buttons': rule } }
