---
title: Meeting notes from automatic transcripts
summary: When automatic transcription finishes a meeting recording, write notes with a summary, decisions and follow-ups, and file the recording under Meetings.
related: [meeting-notes-from-recordings, sort-videos-by-length]
---

Automatically write notes for each meeting recording that automatic transcription has already transcribed. Avenvail uses the transcript it made while processing the file, so nothing is transcribed twice.

Use this one when you've turned on automatic transcription in Processing settings. Without it, [Meeting notes from a recording](/workflows/meeting-notes-from-recordings) transcribes the recording itself.

## Make it yours

- Use your own kinds of meeting: edit the categories in the **AI classify** step. Each one becomes a folder under *Meetings*.
- Get told about long meetings: connect a **Send notification** step after the *Needs manual notes* tag.
- Change what the notes contain: edit the instructions in the **AI generate text** step.

## Set it up

- Turn on automatic transcription for audio or video in [Processing settings](https://docs.avenvail.dev/transcription/transcribing).
- Raise **Longest transcript for AI** if your AI connection takes more text.
