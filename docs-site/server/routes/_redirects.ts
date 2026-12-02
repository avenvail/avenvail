import { redirects } from '../../redirects'

export default defineEventHandler((event) => {
  setResponseHeader(event, 'content-type', 'text/plain; charset=utf-8')
  return Object.entries(redirects)
    .flatMap(([from, to]) => [`${from} ${to} 301`, `${from}/ ${to} 301`])
    .join('\n') + '\n'
})
