---
title: Get notified about important emails
summary: AI reads new email in one mailbox folder and sends your phone a notification only when something needs you, with the sender and the reason.
related: [put-appointments-from-email-on-your-calendar, save-emails-from-a-folder]
---

Turn off your mail app's notifications and hear only about email that needs you. You describe what counts as important in your own words, and each notification says who wrote, the subject and why the email was picked.

When the AI isn't sure, you get the notification anyway, because a missed email costs more than an extra buzz. The email itself stays in your mailbox, unread and unchanged, and nothing is saved to Avenvail.

## Make it yours

- Hear about fewer emails: disconnect the **Unsure** exit of **AI detect**, or raise its **Minimum confidence**.
- Use ntfy, Discord or another service: replace the last step with **Send notification**.
- Keep the important ones: connect **Save file** to the **Yes** and **Unsure** exits of **AI detect**, with **Content** set to the trigger's `message`.

## Set it up

- Every new email in the folder goes to your AI connection. Choose a folder that a mail rule fills, or a local model if the email should stay on your network.
- The Home Assistant connection needs a long-lived access token, and your phone needs the Home Assistant app. The [Home Assistant connection docs](https://docs.avenvail.dev/connections/home-assistant) show both.
