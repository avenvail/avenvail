---
title: Put bills on your Home Assistant calendar
summary: Drop a bill into Bills and it goes on a Home Assistant calendar on its due date, with who to pay and how much, so the whole household sees it.
related: [remind-me-when-bills-are-due, sort-and-tag-documents]
---

Drop a bill into Bills and Avenvail reads who it's from, how much it is and when it's due, then adds a 9 AM event on that day to a Home Assistant calendar, such as the family calendar on the kitchen tablet.

The event says who to pay and how much, and names the file so you can find the bill in Avenvail. Bills without a due date don't get an event.

## Make it yours

- Use a to-do list instead: change the last step's action to `todo.add_item` and its data to `item` and `due_date`, so bills can be ticked off when they're paid.
- Make it an all-day event: send `start_date` and `end_date` instead of the date and time pair.
- Keep the details: add **Set field** steps after **AI extract** to save the payee, amount and due date on the file.

## Set it up

- In Home Assistant, add a calendar that takes new events, such as a **Local calendar**, and put its entity id in **Calendar**.
- The Home Assistant connection needs a long-lived access token. The [Home Assistant connection docs](https://docs.avenvail.dev/connections/home-assistant) show how to make one.
