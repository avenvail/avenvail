---
title: Tag recordings by topic
summary: Transcribe each podcast, lecture or talk, make it searchable by what was said, and tag it with the topics it covers.
related: [meeting-notes-from-recordings, subtitles-for-videos]
---

Automatically build a searchable archive of podcasts, lectures, talks and interviews: upload a recording to Recordings, and Avenvail transcribes it and tags it with the topics it talks about, choosing from your tags and suggesting new ones when none fit.

The transcript stays with the recording, so search finds the moment someone mentioned a name or an idea, and the player shows it as captions with every line a click away. Recordings without speech are tagged *No speech*. For a recording longer than your AI model takes, the tags come from its beginning.

## Make it yours

- Tag only from your own tags: set **When no tag fits** in the **AI suggest tags** step to *Leave the file untagged*, so the list never grows on its own.
- File recordings by subject: add an **AI classify** step with your subjects and a **Move to folder** step after it, as the [meeting notes template](/workflows/meeting-notes-from-recordings) does.
- Keep a summary with each recording: add an **AI summarize** step on the transcript's text and an **Add attachment** step, which search also finds.
- Keep it on your own hardware: Avenvail Transcription runs on your server, and Ollama with a small language model is enough for tags.

## Set it up

- Add a transcription connection, such as [Avenvail Transcription](https://docs.avenvail.dev/transcription/setup), or leave the template's connection empty to use the one set for the instance.
- Add a few tags you use for topics before the first recording, so the AI has something to choose from.
