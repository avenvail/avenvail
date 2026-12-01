# AI provider fixtures

Request and response bodies for the three AI adapters, in the shapes each provider documents:

- `openai/`: the OpenAI chat completions API as OpenAI, Ollama, OpenRouter and Vercel AI Gateway serve it, and the model lists of OpenAI, Ollama, OpenRouter and Vercel AI Gateway.
- `anthropic/`: the Anthropic Messages API and model list.
- `gemini/`: the Gemini API's `generateContent` and model list.

`request-*.json` files are what an adapter must send for a known request; `AiAdapterTests` compares them field by field. `response-*.json` and `models-*.json` are what providers answer; the tests check what Tessra reads from them. When a provider changes its API, update the fixture from its documentation and keep the test.
