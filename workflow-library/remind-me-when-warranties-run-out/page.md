---
title: Remind me when a warranty runs out
summary: Snap a receipt into Warranties and the date its warranty ends is saved on the file and added as a to-do item in Home Assistant.
related: [extract-receipt-details, file-paid-receipts]
---

Take a photo of a receipt and drop it into Warranties. Avenvail reads what you bought, when, and when its warranty ends, saves that date in a **Warranty ends** field, and adds a to-do item due that day to a Home Assistant to-do list.

When the receipt doesn't say how long the warranty is, the step asks AI to count one year from the purchase. AI models are told never to guess, so some leave the date empty instead: check **Warranty ends** on your first few receipts. Receipts without an end date don't get a reminder, and the item is due on the day the warranty ends.

## Make it yours

- Find receipts by end date: filter Files by **Warranty ends** to see what's still covered.
- Read PDF receipts instead: copy the workflow (or change the trigger's file types to documents), put **Read document text** before **AI extract** and give it the text instead of the image.
- Use a calendar instead: replace the last step with **Add to Home Assistant calendar**, so the date shows on the family calendar.

## Set it up

- In Home Assistant, add a to-do list that takes new items, such as a **Local to-do** list, and put its entity id in **To-do list**.
- The Home Assistant connection needs a long-lived access token. The [Home Assistant connection docs](https://docs.avenvail.dev/connections/home-assistant) show how to make one.
