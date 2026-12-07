---
title: Automatically back up new files to S3
summary: Copy every new upload to an S3 bucket such as Cloudflare R2, Backblaze B2 or MinIO, in a folder for its month.
---

Automatically copy every new upload to an S3 bucket, such as Cloudflare R2, Backblaze B2, Wasabi or your own MinIO, in a folder for the month it arrived.

The files stay in Avenvail as they are, so the bucket is an off-site copy rather than a move.

## Make it yours

- Only back up some files: set the trigger's **File types** or **Folder**, such as documents only.
- Keep the library's folders in the bucket: set **Folder** on **Copy to S3** to the file's folder instead of the month.
- Free up space in Avenvail: use **Move to S3** instead of **Copy to S3** for files you only need to keep, not browse.

## Set it up

- Create a bucket and an access key that can write to it, then add an S3 connection with the bucket, its endpoint and the key.
- Files already in your library aren't copied until you run the workflow on them. Select them in **Files**, right-click and choose **Send to workflow**.
