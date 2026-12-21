---
title: Remind me before a warranty runs out
summary: Snap a receipt into Warranties and the date its warranty ends is saved on the file, with a Home Assistant to-do item a month before, while there's still time to claim.
related: [extract-receipt-details, file-paid-receipts]
---

Take a photo of a receipt and drop it into Warranties. Avenvail reads what you bought, when, and when its warranty ends, saves that date in a **Warranty ends** field, and adds a to-do item due a month before it to a Home Assistant to-do list, so there's time to make a claim.

When the receipt doesn't say how long the warranty is, Avenvail counts one year from the purchase date itself, rather than asking AI to guess, and says so on the to-do item. Receipts without a purchase date or an end date don't get a reminder.

## Make it yours

- Get reminded earlier or later: change `add: -1, 'months'` in **Due** on both to-do steps, such as `add: -2, 'weeks'`.
- Assume a longer warranty: change each `add: 1, 'years'` on the steps for receipts without one, such as to `add: 2, 'years'`.
- Find receipts by end date: filter Files by **Warranty ends** to see what's still covered.
- Read PDF receipts instead: copy the workflow (or change the trigger's file types to documents), put **Read document text** before **AI extract** and give it the text instead of the image.
- Use a calendar instead: replace both **Add Home Assistant to-do** steps with **Add to Home Assistant calendar**, so the date shows on the family calendar.

## Set it up

- In Home Assistant, add a to-do list that takes new items, such as a **Local to-do** list, and put its entity id in **To-do list**.
- The Home Assistant connection needs a long-lived access token. The [Home Assistant connection docs](https://docs.avenvail.dev/connections/home-assistant) show how to make one.
