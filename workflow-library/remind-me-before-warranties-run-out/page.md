---
title: Remind me before a warranty runs out
summary: Snap a receipt into Warranties and the date its warranty ends is saved on the file and added as a to-do item in Home Assistant.
related: [extract-receipt-details, file-paid-receipts]
---

Take a photo of a receipt and drop it into Warranties. Avenvail reads what you bought, when, and when its warranty ends, saves that date in a **Warranty ends** field, and adds a to-do item due that day to a Home Assistant to-do list.

When the receipt doesn't say how long the warranty is, it counts one year from the purchase. Receipts AI can't date don't get a reminder.

## Make it yours

- Get reminded earlier: describe the AI extract date as a month before the warranty ends.
- Find receipts by end date: filter Files by **Warranty ends** to see what's still covered.
- Use a calendar instead: replace the last step with **Add to Home Assistant calendar**, so the date shows on the family calendar.

## Set it up

- In Home Assistant, add a to-do list that takes new items, such as a **Local to-do** list, and put its entity id in **To-do list**.
- The Home Assistant connection needs a long-lived access token. The [Home Assistant connection docs](https://docs.avenvail.dev/connections/home-assistant) show how to make one.
