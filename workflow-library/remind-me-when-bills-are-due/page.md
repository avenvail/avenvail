---
title: Get reminded when a bill is due
summary: Drop a bill into Bills and get its payee, amount and due date saved as fields, a notification now, and a reminder on the day it's due.
related: [sort-and-tag-documents, file-paid-receipts]
---

Drop a bill into Bills and Avenvail reads who it's from, how much it is and when it's due, tells you now, and reminds you again on the due date.

The run waits for the due date without holding anything up, for up to 30 days. Bills due later than that get a note to set your own reminder, and when AI can't find a due date on a bill, the first notification says so instead of promising a reminder.

## Make it yours

- Get the reminder earlier: add a date field to **AI extract** described as three days before the due date, and point **Set values** at it.
- Skip bills you've paid: before the reminder, add a **Condition** that your **Status** field isn't *Paid*, and set it when you pay.
- Remind someone else: point the reminder's **Send notification** at another connection, such as a shared household channel.

## Set it up

- Bills from email or downloads go straight into Bills. Scanned paper bills need text first: put **Extract text** on the **No text** exit of **Read document text**.
- Reminders arrive at midnight on the due date in the workflow's time zone. Set it to UTC to keep reminders at midnight UTC.
