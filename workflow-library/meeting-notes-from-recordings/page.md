---
title: Meeting notes from a recording
summary: Transcribe each meeting recording, write notes with a summary, decisions and follow-ups, and file the recording under Meetings by kind of meeting.
related: [meeting-notes-from-transcripts, sort-videos-by-length]
---

Automatically turn each meeting you record on your phone or laptop into notes: upload the recording to Recordings, and Avenvail transcribes it, writes a summary with the decisions and follow-ups, and files it under Meetings as a 1:1, planning, a client call or something else.

The transcript stays with the recording, so search finds what was said, and the player shows it as captions. The notes are a Markdown attachment you can copy into your notes app. A transcript longer than your AI model takes is tagged *Needs manual notes* instead of being summarized in part, so you never get notes that only cover the first half of a meeting.

## Make it yours

- Use your own kinds of meeting: edit the categories in the **AI classify** step. Each one becomes a folder under *Meetings*, and its description tells the model what belongs there.
- Get told about long meetings: connect a **Send notification** step after the *Needs manual notes* tag, with the length from the **Transcribe** step in its text.
- Change what the notes contain: edit the instructions in the **AI generate text** step, such as asking for questions that were left open.
- Keep it on your own hardware: Avenvail Transcription runs on your server, and Ollama with a small language model is enough for the notes.

## Set it up

- Add a transcription connection, such as [Avenvail Transcription](https://docs.avenvail.dev/transcription/setup), or leave the template's connection empty to use the one set for the instance.
- Raise **Longest transcript for AI** if your AI connection takes more text. An hour of talking is about 50,000 characters.
