import { Node, mergeAttributes, nodeInputRule, nodePasteRule } from '@tiptap/core'
import { NodeSelection } from '@tiptap/pm/state'
import { VueNodeViewRenderer } from '@tiptap/vue-3'
import MergeFieldToken from '../components/automations/template/MergeFieldToken.vue'

declare module '@tiptap/core' {
  interface Commands<ReturnType> {
    mergeField: {
      insertMergeField: (expression: string, range?: { from: number, to: number }) => ReturnType
    }
  }
}

export interface MergeFieldOptions {
  onOpen?: (pos: number) => void
}

export const MergeField = Node.create<MergeFieldOptions>({
  name: 'mergeField',
  group: 'inline',
  inline: true,
  atom: true,
  selectable: true,
  draggable: false,

  addOptions() {
    return { onOpen: undefined }
  },

  addAttributes() {
    return {
      expression: {
        default: '',
        parseHTML: el => el.getAttribute('data-expression') ?? '',
        renderHTML: attrs => ({ 'data-expression': attrs.expression }),
      },
    }
  },

  parseHTML() {
    return [{ tag: 'span[data-merge-field]' }]
  },

  renderHTML({ node, HTMLAttributes }) {
    return ['span', mergeAttributes({ 'data-merge-field': '' }, HTMLAttributes), node.attrs.expression]
  },

  renderText({ node }) {
    return node.attrs.expression
  },

  addNodeView() {
    return VueNodeViewRenderer(MergeFieldToken)
  },

  addCommands() {
    return {
      insertMergeField: (expression, range) => ({ chain }) => {
        const node = { type: this.name, attrs: { expression } }
        return range ? chain().insertContentAt(range, node).run() : chain().insertContent(node).run()
      },
    }
  },

  addKeyboardShortcuts() {
    return {
      Enter: () => {
        const { selection } = this.editor.state
        if (selection instanceof NodeSelection && selection.node.type.name === this.name && this.options.onOpen) {
          this.options.onOpen(selection.from)
          return true
        }
        return false
      },
    }
  },

  addInputRules() {
    return [nodeInputRule({ find: /\{\{[^{}\n]*\}\}$/, type: this.type, getAttributes: match => ({ expression: match[0] }) })]
  },

  addPasteRules() {
    return [nodePasteRule({ find: /\{\{[\s\S]*?\}\}/g, type: this.type, getAttributes: match => ({ expression: match[0] }) })]
  },
})
