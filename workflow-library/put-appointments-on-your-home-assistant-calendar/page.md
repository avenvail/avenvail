---
title: Put appointments on your Home Assistant calendar
summary: Snap the appointment card or letter and it goes on a Home Assistant calendar with its time and place, while the photo stays in your library, named after the appointment.
related: [put-bills-on-your-home-assistant-calendar, remind-me-before-warranties-run-out]
---

Appointment cards and letters still come on paper, and Home Assistant can't read paper. Take a photo of one and drop it into Appointments: Avenvail reads what the appointment is, the date, the time, the place and anything you need to do beforehand, and adds it to a Home Assistant calendar, such as the family calendar on the kitchen tablet, with the place as the event's location.

The photo isn't thrown away once the event exists. It's renamed after the appointment, such as *2027-01-15 Dentist check-up with Dr Patel*, and the date is saved in an **Appointment** field, so the letter is easy to find when the receptionist asks for the reference number on it. Filter Files by **Appointment** to see what's coming up.

Appointments without a time go on the calendar as all-day events, and the event says the letter doesn't give a time. Letters without a date don't change anything.

## Make it yours

- Read PDFs too, such as appointment letters sent by email: copy the workflow, change the trigger's file types to documents, and put **Read document text** before **AI extract**, giving it the text instead of the image.
- Get a reminder the day before: add an **Add Home Assistant to-do** step after the calendar step, with **Due** set to `{{ steps.extract.date | add: -1, 'days' }}`.
- Keep the details: add more values to **AI extract**, such as a reference number, and save them in fields.

## Set it up

- In Home Assistant, add a calendar that takes new events, such as a **Local calendar**, and put its entity id in **Calendar**.
- The AI connection's model must read images, such as a vision model in Ollama or any of the hosted ones.
- The Home Assistant connection needs a long-lived access token. The [Home Assistant connection docs](https://docs.avenvail.dev/connections/home-assistant) show how to make one.
