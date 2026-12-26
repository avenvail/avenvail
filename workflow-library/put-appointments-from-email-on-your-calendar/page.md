---
title: Put appointments from email on your calendar
summary: AI finds the appointment in a confirmation email and adds it to a Home Assistant calendar with its time, place and what to bring.
related: [put-appointments-on-your-home-assistant-calendar, get-notified-about-important-emails, put-bills-on-your-home-assistant-calendar]
---

The dentist, the garage and the delivery company all confirm by email, each in their own format. This workflow reads the confirmation and puts it on a Home Assistant calendar, such as the family calendar on the kitchen tablet. The event says which email it came from, so you can check the details.

Reminders for something already booked are left alone, so they don't add a second event. A moved appointment gets a new event, but the old one stays until you delete it, because Avenvail only adds to the calendar. Cancellations don't remove anything either.

## Make it yours

- Read fewer emails: sort confirmations into a mailbox folder with a rule, or fill in **Only from** with your clinic's domain.
- Get a notification too: add **Send to the Home Assistant app** after both calendar steps.
- Keep the confirmation: connect **Save file** to the **Yes** exit of **AI detect**, with **Content** set to the trigger's `message`, and search finds it by its text.
- Use a specialized model: if your AI connection offers [extraction models](https://docs.avenvail.dev/ai#extraction-models-and-language-models), as Cloudflare Workers AI and OpenRouter do, set **Method** in **AI extract** to **Extraction model**. It gives a confidence for each value.

## Set it up

- In Home Assistant, add a calendar that takes new events, such as a **Local calendar**, and choose it in **Calendar**.
- Every new email in the folder goes to your AI connection. Use a local model if it should stay on your network.
- The Home Assistant connection needs a long-lived access token. The [Home Assistant connection docs](https://docs.avenvail.dev/connections/home-assistant) show how to make one.
