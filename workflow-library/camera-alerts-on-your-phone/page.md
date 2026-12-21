---
title: Send camera alerts that say what's happening
summary: When a camera sees motion while nobody's home, your phone shows the picture with one sentence from AI on who or what is there, through the Home Assistant app.
related: [package-photos-on-your-phone, save-home-assistant-camera-snapshots]
---

A motion alert that only says "Motion at Driveway" makes you open the camera app to find out it was a cat. This workflow puts the answer in the notification. A Home Assistant automation calls the workflow when a camera sees motion or a person. Avenvail checks whether anyone is home, gets the camera's image, and asks AI to describe it in one sentence, such as "A person carrying a box is walking to the front door."

The notification shows the photo and the description, and opens the photo in Avenvail when tapped, through a share link that lasts a week. Each alert's photo is saved in Camera alerts, in a folder per month.

## Make it yours

- Alert while you're home too: turn off **Only when nobody's home** when you add the template, or remove the **Condition** step.
- Use another check, such as a vacation mode helper: change **Entity** on **Read Home Assistant state** to `input_boolean.vacation_mode`, and the Condition to check that **state** equals `on`.
- Skip empty pictures: add an **AI detect** step after **Get camera snapshot** that asks whether a person, animal or vehicle is in the picture, and connect only its **Yes** output.
- Keep the link longer: change **Link expires after** on **Send to the Home Assistant app**, or leave it empty so the link never expires.

## Set it up

- Whether anyone is home comes from `zone.home`, which counts the people Home Assistant tracks as home. Their phones need the Home Assistant app with location on, or another device tracker assigned to each person.
- The phone needs the Home Assistant app signed in to your Home Assistant. Type its notify action, such as `notify.mobile_app_pixel_9`, when you add the template, or leave it empty and choose the phone in **Phone** in the editor.
- Your phone fetches the photo from Avenvail's share link, so Avenvail must be reachable from the phone at its [base URL](https://docs.avenvail.dev/self-hosting/configuration#core), such as through a VPN when you're away.
- In Home Assistant, add a `rest_command` that posts `{"camera": "camera.driveway"}` to the workflow's webhook URL, and call it from a motion or person-detected automation. The [camera snapshots guide](https://docs.avenvail.dev/guides/home-assistant-camera-snapshots) has the YAML.
