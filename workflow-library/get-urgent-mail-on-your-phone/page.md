---
title: Get urgent mail on your phone
summary: Scan or forward your mail into Avenvail and every letter gets a summary that search finds. The ones that need action soon reach your phone through the Home Assistant app.
related: [sort-and-tag-documents, put-bills-on-your-home-assistant-calendar]
---

Home Assistant can tell you the mail arrived, but not what's in it. Scan your letters, or forward the ones that come by email, into Mail, and Avenvail reads each one, writes a sentence on who it's from, what it's about and any deadline or amount, and decides whether it needs action within two weeks: a payment due, a final notice, a form to send back or an appointment.

Those letters are tagged *urgent* and the summary goes to your phone through the Home Assistant app, such as "City Power says the December bill of $84.20 is overdue and must be paid by January 5." Tapping it opens the letter through a share link that lasts a day. When AI isn't sure, you get the notification too.

Every letter keeps its summary as an attachment, so the paperwork becomes searchable by what it's about, not just by the words printed on it. Avenvail reads the text a document already contains, so a scan without text is tagged *No text*; most scanner apps add the text, or connect **Extract text** to the **No text** exit of **Read document text** to read those too.

## Make it yours

- Change what counts as urgent: edit the question and instructions in **AI detect**, such as adding "anything from the school".
- Read photos of letters: copy the workflow, change the trigger's file types to images, remove **Read document text**, and give **AI summarize** and **AI detect** the image instead of the text.
- Keep letters private on the phone: turn off **Attach a file** in **Send to the Home Assistant app**, so the notification only has the summary.
- File letters as they come in: add an **AI classify** step and **Move to folder**, or use the *Sort and tag documents from an inbox* template next to it.

## Set it up

- The phone needs the Home Assistant app signed in to your Home Assistant. Type its notify action, such as `notify.mobile_app_pixel_9`, when you add the template, or leave it empty and choose the phone in **Phone** in the editor.
- The link to the letter only opens where Avenvail is reachable at its [base URL](https://docs.avenvail.dev/self-hosting/configuration#core), such as through a VPN when you're away.
- To scan straight into Mail, point a scanner app or a [watched folder](https://docs.avenvail.dev/self-hosting/watched-folders) at it.
- The Home Assistant connection needs a long-lived access token. The [Home Assistant connection docs](https://docs.avenvail.dev/connections/home-assistant) show how to make one.
