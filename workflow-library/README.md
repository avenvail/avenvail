# Workflow library

Avenvail's official workflow templates, one folder per template. The server, the public demo and the website read these files, so each template is written once.

```text
workflow-library/<slug>/template.json
```

- `<slug>` is lowercase words joined by dashes and becomes the template's web address, so don't rename a shipped folder.
- `template.json` is the [template format](https://docs.avenvail.dev/automations/templates#the-template-format) with an `id` that starts with the owning plugin's id, such as `avenvail.ai.receipts`. When that plugin is turned off or not installed, the template isn't offered.

How to add one: [Workflow library](https://docs.avenvail.dev/development/workflow-library) in the development docs.
