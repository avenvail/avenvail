---
title: Save camera snapshots from Home Assistant
summary: When a Home Assistant automation runs, such as when a camera sees motion or the doorbell rings, save that camera's image in a folder per camera and month.
guide: /guides/home-assistant-camera-snapshots
related: [organize-files-by-type, back-up-to-s3]
---

Keep a snapshot from your cameras every time something happens at home, filed by camera and month and searchable with the rest of your files.

Home Assistant decides when: a motion sensor, a doorbell press or any other automation calls the workflow's webhook with the camera's entity id, and Avenvail fetches the image through Home Assistant, so no files pass through the automation.

## Make it yours

- Keep the event: add `"event": "motion"` to the request and put `{{ trigger.body.event | default: 'snapshot' }}` in **Save file**'s **Name**, so names say what happened.
- Describe what the camera saw: add **AI describe image** after **Get camera snapshot** and save the description as an attachment, so search finds snapshots by what's in them.
- Clean up old snapshots: add a schedule workflow that moves files tagged *camera snapshot* older than 30 days to the trash.
- Get told about it: add **Send notification** after **Save file** with the camera's name and the snapshot attached.

## Set it up

- In Home Assistant, add a `rest_command` that posts `{"camera": "camera.front_door"}` to the workflow's webhook URL, and call it from an automation. The [guide](https://docs.avenvail.dev/guides/home-assistant-camera-snapshots) has the YAML.
