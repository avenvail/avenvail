# Workflow library

Avenvail's official workflow templates, one folder per template. The server, the public demo and the website (avenvail.dev/workflows) read these files, so each template is written once.

```text
workflow-library/catalog.json            what the server lists for the library (generated)
workflow-library/<slug>/template.json    the template
workflow-library/<slug>/page.md          its page on the website
workflow-library/<slug>/example/         a verified run: result.json, assets.json and the input file
```

- `<slug>` is lowercase words joined by dashes and becomes the template's web address, so don't rename a shipped folder.
- `template.json` is the [template format](https://docs.avenvail.dev/automations/templates#the-template-format) with an `id` that starts with the owning plugin's id, such as `avenvail.ai.receipts`. When that plugin is turned off or not installed, the template isn't offered.
- A website page is published once `page.md` has an introduction, two ways to make it yours, and `example/` holds a real run captured with `pnpm capture-example` in `website/`.

After adding or changing a template, refresh the catalog with `UPDATE_WORKFLOW_CATALOG=1 dotnet test Avenvail.Tests --filter WorkflowLibraryTests` from `backend/`.

Template definitions (`template.json`, `page.md`) are MIT licensed, so anyone can copy them into their own instance. Example files keep the licence listed for each in its `example/assets.json`.

How to add one: [Workflow library](https://docs.avenvail.dev/development/workflow-library) in the development docs.
