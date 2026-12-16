---
title: Back up phone photos to Immich without duplicates
summary: Send each new photo or video from your phone to an Immich album, file it by month, and move copies you already have to the trash.
guide: /guides/photos-to-immich
related: [send-photos-to-immich, sort-videos-by-length]
---

Every photo and video your phone syncs in goes to an Immich album and into a folder for its month, and copies you already have go to the trash instead of piling up.

Sync apps re-send files after a reinstall or a new phone. **Check if file exists** compares the file's bytes, so those repeats never reach Immich or your folders. When copies arrive together, such as the same photo synced twice, it counts only older copies, so the first one is always kept and backed up. No AI.

## Make it yours

- Keep location private: add **Remove image metadata** before **Upload to Immich**, so GPS and camera details stay out of the copy.
- File by the day the photo was taken: change **Subfolders** to use `trigger.file.takenAt` instead of the upload date.
- Leave duplicates alone: replace **Move to trash** with **Add tags** for a *duplicate* tag, and check them yourself.

## Set it up

- Sync your phone's camera folder to the server and add a [watched folder](https://docs.avenvail.dev/self-hosting/watched-folders) that imports into Phone camera.
- Create an API key in Immich (Account settings › API keys), then add an Immich connection with your Immich address and the key.
