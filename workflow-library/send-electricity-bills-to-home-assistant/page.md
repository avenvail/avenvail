---
title: Send electricity bills to Home Assistant
summary: Drop an electricity bill into Utility bills and the kWh used and the amount billed go to Home Assistant, so your dashboards show what you actually paid.
related: [put-bills-on-your-home-assistant-calendar, sort-and-tag-documents]
---

Home Assistant knows what your meters measured, but only the bill knows what you paid. Drop an electricity bill into Utility bills and Avenvail reads the kWh billed and the total, then sets two number helpers in Home Assistant.

From there, show them on a dashboard, compare them with what your energy sensors measured, or work out what a kWh really costs you with a template sensor. Bills without a kWh figure, such as a water bill in the same folder, are skipped, and the cost is only sent when the bill shows one. The helpers hold whichever bill ran last, so add older bills before the newest one. Avenvail reads the text a bill already contains, so a scanned bill without text is skipped; connect **Extract text** to the **No text** exit of **Read document text** to read scans too.

## Make it yours

- Track gas or water too: copy the workflow, point it at another folder and change what **AI extract** reads.
- Keep a history: save the kWh and cost as fields on the file, so Avenvail can list every bill with its numbers.
- Get told about it: add **Send notification** after the last step with the amount billed.

## Set it up

- In Home Assistant, add two **Number** helpers, one for kWh and one for the cost, with a maximum higher than your largest bill. Put their entity ids in **kWh helper** and **Cost helper**.
- The Home Assistant connection needs a long-lived access token. The [Home Assistant connection docs](https://docs.avenvail.dev/connections/home-assistant) show how to make one.
