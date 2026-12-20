---
title: Send package photos to your phone
summary: When the doorbell camera sees someone, AI checks the picture for a package, and when there is one, your phone shows the photo through the Home Assistant app.
related: [save-home-assistant-camera-snapshots, notify-on-quarantine]
---

Know when a delivery arrives, with a photo to prove it. A Home Assistant automation calls the workflow when the doorbell rings or the porch camera sees someone. Avenvail gets the camera's image, asks AI whether a package is in it, and only when there is one saves the photo in Deliveries and sends it to your phone.

The notification shows the photo and opens it in Avenvail when tapped, through a share link that lasts a week. Pictures without a package are not saved.

## Make it yours

- Tell the whole household: add a second **Send to the Home Assistant app** step with another phone.
- Catch it when it's taken: run the workflow again when the porch camera sees someone leave, and ask AI whether the package is still there.
- Keep the link longer: change **Link expires after** on **Send to the Home Assistant app**, or leave **Attach a file** empty and open the photo in Avenvail instead.

## Set it up

- The phone needs the Home Assistant app signed in to your Home Assistant. Choose it in **Phone** after importing, or type its notify action, such as `notify.mobile_app_pixel_9`.
- Your phone fetches the photo from Avenvail's share link, so Avenvail must be reachable from the phone at its [base URL](https://docs.avenvail.dev/self-hosting/configuration#core), such as through a VPN when you're away.
- In Home Assistant, add a `rest_command` that posts `{"camera": "camera.front_door"}` to the workflow's webhook URL, and call it from a doorbell or person-detected automation. The [camera snapshots guide](https://docs.avenvail.dev/guides/home-assistant-camera-snapshots) has the YAML.
