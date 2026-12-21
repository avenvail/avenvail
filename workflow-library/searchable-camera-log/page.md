---
title: Keep a searchable log of camera alerts
summary: When a camera sees motion while nobody's home, saves the picture with an AI description you can search later, and sends both to your phone through the Home Assistant app.
related: [save-home-assistant-camera-snapshots]
---

Home Assistant can already describe a camera picture in a notification. What it doesn't keep is a record you can search. This workflow files every alert's photo in your library with its description, so next month you can search for "white van" or "person with a box" and find the picture, the camera and the time.

A Home Assistant automation calls the workflow when a camera sees motion or a person. Avenvail checks whether anyone is home, gets the camera's image, and asks AI to describe it, such as "A person in a red jacket is carrying a box to the front door." The photo is saved in Camera alerts, in a folder per month, tagged *camera alert*, with the description as an attachment that search reads. Your phone gets the photo and the description too, and tapping the notification opens the photo in Avenvail through a share link that lasts a week.

Package deliveries are a good use for it. Call the workflow from your doorbell or porch camera's automation, and every delivery while you're out is on your phone with a photo, and stays findable: search for "package" or "box on the doorstep" to see when a parcel arrived, which helps when a courier says it was delivered and it wasn't.

## Make it yours

- Log while you're home too: remove **Read Home Assistant state** and **Condition**, and connect the trigger straight to **Get camera snapshot**.
- Use another check, such as a vacation mode helper: change **Entity** on **Read Home Assistant state** to `input_boolean.vacation_mode`, and **Condition** to check that **State** equals `on`.
- Log without a notification: remove **Send to the Home Assistant app**.
- Skip empty pictures: add an **AI detect** step after **Get camera snapshot** that asks whether a person, animal or vehicle is in the picture, and connect only its **Yes** output.
- Keep a log of deliveries only: add an **AI detect** step after **Get camera snapshot** that asks "Is there a package or parcel in the picture?", connect only its **Yes** output, and save into a *Deliveries* folder instead of *Camera alerts*.

## Set it up

- Whether anyone is home comes from `zone.home`, which counts the people Home Assistant tracks as home. Their phones need the Home Assistant app with location on, or another device tracker assigned to each person.
- The phone needs the Home Assistant app signed in to your Home Assistant. Type its notify action, such as `notify.mobile_app_pixel_9`, when you add the template, or leave it empty and choose the phone in **Phone** in the editor.
- Your phone fetches the photo from Avenvail's share link, so Avenvail must be reachable from the phone at its [base URL](https://docs.avenvail.dev/self-hosting/configuration#core), such as through a VPN when you're away.
- In Home Assistant, add a `rest_command` that posts `{"camera": "camera.driveway"}` to the workflow's webhook URL, and call it from a motion or person-detected automation. Keep a cooldown in that automation so one visitor doesn't log dozens of photos. The [camera snapshots guide](https://docs.avenvail.dev/guides/home-assistant-camera-snapshots) has the YAML.
