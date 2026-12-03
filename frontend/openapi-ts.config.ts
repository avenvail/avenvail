import { defineConfig } from '@hey-api/openapi-ts'

export default defineConfig({
  input: 'app/api/openapi.json',
  output: 'app/api/generated',
  plugins: ['@hey-api/typescript'],
})
