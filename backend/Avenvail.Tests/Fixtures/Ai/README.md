# AI provider fixtures

Request and response bodies for the three AI adapters, in the shapes each provider documents:

- `openai/`: the OpenAI chat completions API as OpenAI, Ollama, OpenRouter and Vercel AI Gateway serve it, and the model lists of OpenAI, Ollama, OpenRouter and Vercel AI Gateway.
- `anthropic/`: the Anthropic Messages API and model list.
- `gemini/`: the Gemini API's `generateContent` and model list.
- `decisions/`: decision requests and answers in OpenAI's format (Vercel AI Gateway's documented example) and TypeSafe's System One format (OpenRouter's documented example), and a Vercel model list with decision and extraction models. Vercel's model list reference doesn't yet name the `decision` and `extraction` types; they come from its model catalog.
- `extractions/`: Cloudflare's Clairic extraction format, which OpenRouter's alpha extractions API copies. The response follows Cloudflare's documented example and output schema inside the `/ai/run` envelope.

`request-*.json` files are what an adapter must send for a known request; `AiAdapterTests` compares them field by field. `response-*.json` and `models-*.json` are what providers answer; the tests check what Avenvail reads from them. When a provider changes its API, update the fixture from its documentation and keep the test.
