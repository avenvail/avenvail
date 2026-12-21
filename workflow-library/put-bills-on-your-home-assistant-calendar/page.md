---
title: Put bills on your Home Assistant calendar
summary: Drop a bill into Bills and it goes on a Home Assistant calendar on its due date, with who to pay and how much, so the whole household sees it.
related: [remind-me-when-bills-are-due, sort-and-tag-documents]
---

Drop a bill into Bills and Avenvail reads who it's from, how much it is and when it's due, then adds a 9 AM event on that day to a Home Assistant calendar, such as the family calendar on the kitchen tablet.

The event says who to pay and how much, and names the file so you can find the bill in Avenvail. Bills without a due date don't get an event. Avenvail reads the text a bill already contains, so a scanned bill without text is skipped; connect **Extract text** to the **No text** exit of **Read document text** to read scans too.

## Make it yours

- Use a to-do list instead: replace the last step with **Add Home Assistant to-do**, so bills can be ticked off when they're paid.
- Make it an all-day event: set **Starts** to just the due date and leave **Ends** empty.
- Keep the details: add **Set field** steps after **AI extract** to save the payee, amount and due date on the file. The amount is text with its currency, such as $84.20, so save it in a text field; for a number field, change the amount in **AI extract** to a number.

## Set it up

- In Home Assistant, add a calendar that takes new events, such as a **Local calendar**, and put its entity id in **Calendar**.
- The Home Assistant connection needs a long-lived access token. The [Home Assistant connection docs](https://docs.avenvail.dev/connections/home-assistant) show how to make one.
