---
title: Automatically organize files by type
summary: Move each new upload into Images, Videos, Documents, Audio or Archives, with a Switch and no AI.
related: [sort-and-tag-screenshots]
---

Automatically move every new upload into a folder for its kind: Images, Videos, Documents, Audio or Archives.

One **Switch** step checks the file's type and sends it down the matching branch. No AI, nothing to configure.

## Make it yours

- Split a kind further: add a **Switch** on the file's extension after the Documents branch, such as PDFs and spreadsheets apart.
- Leave some files where they are: delete a branch, and those files stay in the folder they were uploaded to.
- Date the folders: set **Subfolders** on **Move to folder**, such as `{{ trigger.file.uploadedAt | date: 'yyyy' }}`.

## Set it up

- Existing files aren't moved until you run the workflow on them. Select them in **Files**, right-click and choose **Send to workflow**.
