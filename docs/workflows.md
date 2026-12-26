# Automation workflows

- **Status:** Implemented. The workflow schema (`schemaVersion: 2`) and version 1 plugin contracts are experimental: they may still change before 1.0, but only for reasons found while implementing (a failing test, a demonstrated limitation), and each change is recorded here.
- **Date:** 2026-11-30
- **Decision record:** [ADR 0012](adr/0012-automation-workflows.md)
- **Built:** delivery steps 1 to 9: engine, core nodes, API, history, editor, test workspace, intake and quarantine, then fields, attachments, search, connections, AI, OCR and templates. See [Implementation notes](#implementation-notes).

A workflow is a trigger followed by a directed acyclic graph of steps. Each step is a node supplied by a plugin, built in or community. Each step runs as its own durable job on the queue (ADR 0009). That means each step retries on its own, a broken step never blocks the server, and every run has a step-by-step history.

There are two kinds of workflow, built from the same engine and nodes:

- **Intake workflows** run between receiving an upload and saving it. A run starts with "File received", and content reaches the library only through a Save file step. In between, steps can strip metadata, crop, convert, read text or classify, and then save the result, the original or both, with folders, tags, fields and attachments. Content that fails processing goes to private quarantine, never to the library unless the user explicitly allows it.
- **Library workflows** react to things that happen to saved files (processed, tagged, moved, a manual run) and act on them.

This document fixes what plugin authors, the editor and the engine depend on: definitions, drafts and revisions, the node contract, values and references, file content inside a run, data on files, connections, branching, execution, idempotency, testing, history, security and limits. The delivery order and the required test coverage are at the end.

## Goals

- **Open-ended.** New capabilities (an AI provider, a crop algorithm, an OCR engine, a notification service) arrive as plugins that add nodes and connection types. Core never needs to know about them.
- **Shape uploads before they land.** A ShareX screenshot can lose its EXIF, be trimmed, be classified, and land in the right folder with tags and attached text. The unprocessed file is never served.
- **Richer data on files.** Typed fields and attachments that are searchable, filterable, private by default and traceable to where they came from.
- **Correct before clever.** Every step is a durable boundary, every internal mutation is idempotent, and every run can be explained after the fact.
- **One contract.** Built-in nodes use the same contract as community nodes, and the same descriptors can later describe nodes served by external workers.

## Non-goals

- A general automation platform. Workflows are about files and the things around them. They never run user-supplied code.
- Code nodes, expression languages, loops and recursion. Values are literals, typed references and logic-free templates.
- Loading plugins at runtime. Nodes and connection types are compiled in (ADR 0010). External workers would be a later contract that reuses the same descriptors.
- Parallel steps inside one run, distributed workers, or anything beyond the single-container default with SQLite.

## Concepts

| Term | Meaning |
| --- | --- |
| Workflow | A named automation owned by one user, of kind `intake` or `library`, enabled or disabled. |
| Draft | The editable definition of a workflow. One per workflow. Never executed except in tests. |
| Revision | An immutable, validated, published copy of a draft. Runs always use the revision they started with. |
| Trigger | The first node. It decides which events start a run and what the run starts with. |
| Node type | A kind of step: a serializable descriptor plus an executor, registered by a plugin, with a major version. |
| Step | One use of a node type in a workflow, with its own id and settings. |
| Port, edge | A named exit of a step, and a link from a port to another step. |
| Run | One execution of a revision for one event. |
| Step run | One step's execution within a run: state, attempts, outputs, error, timing, versions. |
| Subject | The library file a run is about. Fixed when the run starts; see [Subject and targets](#subject-and-targets). |
| Working file | File content in progress inside a run: staged bytes plus a name and detected type. Never in the library and never served. |
| Working attachment | Large text or structured output in progress inside a run, passed by reference. |
| Quarantine | Private holding area for received content whose intake run did not save it. |
| Upload profile | Settings for how uploads from a token or the web app are handled, including which intake workflow applies. |
| Connection | A configured outside service (an AI provider, a Discord webhook) that nodes use through a capability. |
| Field | A typed, user-defined value on a file. |
| Attachment | Named text or structured content stored with a file. |

## Drafts and revisions

- Each workflow has one **draft**: editable, saved as the user works, allowed to be invalid.
- **Publishing** validates the draft and copies it into a new immutable **revision**. Only a published, valid revision can be enabled. Enabling always means "run the latest published revision".
- Runs started before a publish keep their revision. Revisions are never edited, upgraded or rewritten after publishing.
- Tests run the draft (see [Testing](#testing)).
- The editor shows when the draft differs from the published revision, and can discard the draft back to it.

## Definition format

Definitions are canonical JSON. The editor is the normal way to change them; import and export use the same JSON. Existing resources (folders, tags, fields, connections, tokens, workflows) are always referenced by **stable id**, never by name. The editor shows their current names.

This intake workflow is assigned to the upload profile of the ShareX token (see [Upload profiles](#upload-profiles)). It strips metadata from every image, trims it, saves the result as the primary file, and on wide screenshots also keeps the cleaned, untrimmed version. Uploads from that token that aren't images fail the trigger's filter and are rejected, because an explicitly assigned workflow fails closed.

```json
{
  "schemaVersion": 2,
  "kind": "intake",
  "trigger": {
    "type": "avenvail.core.file-received@1",
    "settings": { "mimeTypes": ["image/*"] }
  },
  "steps": [
    { "id": "clean", "type": "avenvail.images.strip-metadata@1", "settings": { "content": { "ref": "trigger.content" } } },
    { "id": "trim", "type": "avenvail.images.auto-crop@1", "settings": { "content": { "ref": "steps.clean.content" } } },
    {
      "id": "save",
      "type": "avenvail.core.save-file@1",
      "settings": {
        "content": { "ref": "steps.trim.content" },
        "primary": true,
        "folder": { "id": "0193a1…" },
        "createPath": { "template": "{{ trigger.content.receivedAt | date: 'yyyy-MM' }}" },
        "tags": [{ "id": "0193b2…" }]
      }
    },
    {
      "id": "is-wide",
      "type": "avenvail.core.condition@1",
      "settings": { "rules": [{ "value": { "ref": "trigger.content.width" }, "operator": "gte", "operand": 3000 }] }
    },
    {
      "id": "keep-untrimmed",
      "type": "avenvail.core.save-file@1",
      "settings": { "content": { "ref": "steps.clean.content" }, "folder": { "id": "0193c3…" } }
    }
  ],
  "edges": [
    { "from": "trigger", "to": "clean" },
    { "from": "clean", "to": "trim" },
    { "from": "trim", "to": "save" },
    { "from": "save", "to": "is-wide" },
    { "from": "is-wide", "port": "true", "to": "keep-untrimmed" }
  ],
  "options": { "maxConcurrentRuns": 4, "onFailure": "quarantine", "history": "standard", "fieldWrites": "keep-user-values" }
}
```

- `type` is a node type id and major version, `id@version`, pinned by the revision.
- A step `id` is unique in the workflow, lowercase letters, digits and dashes, and never changes once the step exists. `name` is an optional label.
- The order of `steps` and `edges` in the JSON has no meaning. Dependencies come only from edges.
- An edge without `port` uses the step's only port, `next`.
- `options` hold every per-revision setting (concurrency, `onFailure`, history mode, field write default, time zone). They are stored only in the definition, never copied into other tables. Workflow-level state that isn't part of a revision (name, enabled, intake priority) lives on the workflow.
- `onError` on a step is `fail` (default), `continue` or `route` (see [Errors](#errors)). `continue` is only allowed on steps with exactly one output port (`next`); validation rejects it on conditions, switches and any node with several ports, where it would be unclear which branch to take. Those use `route` or `fail`.
- Unknown fields are rejected at the top level and by each node's settings schema.
- The public schemas are [version 2](schemas/workflow-v2.json) and [version 1](schemas/workflow-v1.json). A change that old definitions can't satisfy is a new `schemaVersion` with an explicit upgrade that produces a draft, never a silent rewrite of a revision.

### Validation

Validation returns a list of issues, each with `severity` (`error` or `warning`), a stable `code` (such as `reference_not_ancestor`), `stepId` when it concerns a step, `path` (a JSON Pointer into that step's settings, such as `/folder/id`) and a `message`. The editor uses them to highlight the exact node and field. Publishing is refused while any `error` remains; warnings (a conditional ancestor reference with a default, an unsafe node with retries raised) are shown but don't block.

Publishing reports an error when any of these fail:

- Exactly one trigger of the workflow's kind, every step reachable from it, and no cycles.
- Edges only leave ports the node declares (ports may depend on settings, as with a switch).
- Every node type and major version is registered, its plugin is enabled, and the node is allowed in this kind of workflow and for this owner.
- Settings pass the node's schema. Required inputs are present.
- **References follow the graph.** A reference may point only at the trigger or at an **ancestor**: a step with a path of edges to the referencing step. References to steps on unrelated branches are rejected. A reference to an ancestor that some path can skip ("conditional ancestor") is allowed only where the input is optional or has a default; otherwise the editor asks for a default or a restructure.
- Referenced resources exist, belong to the owner (or are shared with them, for connections) and have the right type.
- Primary Save rules (see [Primary save](#primary-save)).
- Limits: at most 50 steps and 100 edges, definitions at most 256 KiB.

## Values

### Forms

A setting that the node's schema marks as bindable takes one of three forms. Fields that aren't bindable only take literals.

| Form | Example | Meaning |
| --- | --- | --- |
| Literal | `"draft"`, `1920`, `true`, `{ "id": "0193…" }` | The value itself. Resource values are ids. |
| Reference | `{ "ref": "steps.ocr.text" }` | A value from the run, keeping its type. |
| Template | `{ "template": "Shot {{ trigger.file.name }}" }` | A string with placeholders. Only for string inputs. |

Templates are an explicit form, so a literal string containing `{{` is just text.

### Missing, null and empty

These are different values and the engine never confuses them:

| Value | Meaning | Example |
| --- | --- | --- |
| missing | The path doesn't exist in this run | The referenced step was skipped, or a field isn't set on the file |
| `null` | The path exists and has no value | `takenAt` on a screenshot without a capture date |
| `""`, `[]` | An empty string or list | An OCR step that found no text |
| `false`, `0` | Real values | `width` of 0 is a value, not absence |

- Settings schemas mark each input `required` (must be present) and, separately, `nullable` (may be `null`).
- A **required** input that resolves to missing fails the step with `input_missing`, a permanent error naming the reference. It is never silently defaulted.
- A required input that resolves to `null` fails with `input_null` unless it is also nullable, in which case `null` is passed.
- An **optional** input that resolves to missing uses the node's default. `null` is passed as `null` if the input is nullable, and otherwise treated as missing.
- Conditions have explicit operators: `exists` (not missing), `is null`, `is empty` (`""` or `[]`), alongside comparisons. Comparisons on missing or `null` values are false; the run log notes which.
- Templates render `null` and missing as an empty string only when the placeholder uses the `default` filter (`{{ steps.ai.topic | default: 'Other' }}`) or the `optional` filter. Otherwise a missing or `null` value in a template fails the step with `input_missing`.

### What a run can read

| Path | Value |
| --- | --- |
| `trigger` | What the trigger produced, frozen at run start: `trigger.content` (intake), `trigger.file` (library), `trigger.processing` (File ready), `trigger.event`. |
| `subject` | The run's subject file as it is now, loaded fresh before each step. Missing in an intake run until the primary file is saved. |
| `steps.<id>` | Outputs of an ancestor step. |
| `run` | `run.id`, `run.startedAt`, `run.workflowId`, `run.test`. |
| `owner` | `owner.id`, `owner.username`. Never email addresses or credentials. |

A **file** value has `id`, `name`, `originalName`, `extension`, `mimeType`, `category`, `size`, `createdAt`, `takenAt`, `width`, `height`, `folder` (`id`, `name`, `path`), `tags` (`id`, `name`), `fields` (by field id, with `key` for display), `attachments` (`id`, `name`, `kind`), `email` (`from`, `fromName`, `subject`, `date`, `messageId`; missing, not `null`, unless the file was saved from an email) and `source` (`web` or `api`, plus `tokenId` and `profileId`; ShareX uploads are `api` uploads from the token it was configured with). Shares are never readable from a file value.

A **content** value has `id`, `name`, `extension`, `mimeType`, `category`, `size`, `sha256`, `width`, `height`, `takenAt`, `receivedAt` and `source`. Its bytes are reachable only by nodes, through the content API.

**Encode jobs.** Each encode a step asks for is a `MediaEncodeJob` row (run, step or `edits:<itemId>`, generation, idempotency key, remote id, state). A connection takes at most the worker's `maxJobs` unreleased rows, counted in the same write transaction that adds one. A row is released (its files deleted on the worker by `media.encode.release`) when its step's result is saved, when the step fails for good (with any unfinished encode applying edits for it, which is given up unless a step of the run that hasn't finished reads the edit step that made the content, through a binding or placeholder, since that step would reuse it; the run's end releases it otherwise), when the run ends however it ends, and at once when the worker refuses the upload as busy, stopping or out of scratch space, so a waiting step holds no place. A result the worker lost between its status and the download (`job_not_found`) is encoded again under the next generation, like a job lost in a restart. The library input of an encode counts toward the run's working room once per file (`WorkingItem.InputFileId`, `InputBytes`), however many steps encode it, and filling an item with applied edits doesn't count as a new working file. Media connections tested before 0.17 are given the `encode` feature by a migration (`BackfillMediaEncodeFeature`).

**Pending media edits.** Video edit steps (Trim video, Resize video, Change frame rate, Edit audio, Remove media metadata) don't encode. Each creates a working file with no bytes yet: its `SourceId` is the original working file and `Edits` the edits composed so far, always from that original, so chained edits never stack encodes. Such a content value carries `pending`, the edits described for people, with `size` 0 and an empty `sha256`. Before a step that doesn't declare `AcceptsPendingEdits` runs, the engine applies the pending edits on the content its settings reference: one encode job per pending working file (key `{runId}:edits:{itemId}:g{generation}`), shared by every step that reads it, filling the working file in place and setting `AppliedAt`. A quick step first moves to the long-job lane (`workflow.step.long`, no attempt used) and applies them there, within `MaxLongTimeout`, since sending a large video can outlast a quick step's limit; it then starts again with its own time limit, back on its own lane. Content counts as read through a content setting or through a binding or template placeholder in the settings, such as `{{ steps.trim.content.size }}` in a condition (plain text that only looks like a path doesn't count), and once applied, later steps see its new name, size, checksum and dimensions in place of what the edit step recorded. Edits that leave the picture as it is copy the streams, every sound track included, in the original container (MP4, MOV, MKV or WebM; Matroska for any other the worker reads); sound-only files keep their format (MP3, FLAC, WAV, Ogg, M4A, otherwise Matroska audio). Others make H.264 at CRF 18 in MP4. Removing metadata uses the `transform` goal, so the original is never returned with its tags. Compress video, Convert video, Extract audio, Extract video frame and Make GIF accept pending edits and fold them into their own recipe: Convert takes every edit (with `copyWhenSame`, so an unchanged picture already in the chosen codec is copied), Extract audio takes the trim, metadata and a bitrate from Edit audio, and Extract video frame takes the trim as its timeline and the resize as a size limit, through the worker's `frame` recipe; Make GIF starts at the trim's start, ends at the earlier of the trim's end and its own length, and takes the smaller of each size and frame rate. Compress and Convert check the codec against the container and the CRF against the codec's scale (51 for H.264 and H.265, 63 for AV1 and VP9) when the workflow is validated and again when the step runs. The worker estimates each encode's memory from the codec, picture sizes, threads and HDR handling (fitted to measurements at 1 to 32 threads), lowers the threads until it fits the worker's memory, and refuses one that won't fit even with one thread (`encode_needs_memory`) before it reserves scratch. An encode or frame that runs out of memory anyway (exit 137) runs again with half the threads, down to one, before failing with `encode_out_of_memory`; job status gives `threads`, `attempts` and the highest `peakMemoryBytes` of all attempts. SVT-AV1 gets `lp` up to 6, its highest level of parallelism, and its estimate goes by the pictures each level holds (74 up to level 3, then 107, 140 and 305). H.265 leaves x265's frame threads to its own choice from the thread pool: ffmpeg's `-threads` would set one frame thread per thread, which x265 refuses above 16 and which costs memory. Opening a pending working file's bytes fails with the retryable `media_edits_pending`. Change frame rate skips a video whose average and busiest second (`MediaDetails.PeakFrameRate`, from the worker's packet count; null for facts read before 0.17, which then go by the average) are within the cap, the second allowed one frame over the cap rounded up, the same test the worker uses for the `frame_rate` edit. The worker counts both from the picture's packets on every probe and again for each capped encode (`r_frame_rate` comes from the first frames and Matroska's average is a guess, so neither can say a video is steady), in one streamed ffprobe read from the start (`FrameCounter`: no seeks, which skipped MPEG-TS packets; a 64-packet reorder queue; probes skip keeping per-frame timestamps; capped encodes enforce `MEDIA_MAX_DURATION` from the picture's start even if the header omits or understates duration, and all counts cap total frames). Packets flagged `D` (discarded, such as an MP4 edit list's lead-in) aren't counted. A video is steady only when every frame lies within 2 ticks of the line from its first frame to its last (plus ffprobe's microsecond rounding) and the last packet's duration matches the cadence; anything else, a 30 to 24 fps change, 60 then 30 fps at a 1/60 time base, a pause or a long-held last frame, is variable, since `fps` would repeat frames there. Small jitter therefore counts as variable, which only costs B-frames. The reported average snaps to the closest whole or standard NTSC rate when it's within its first and last times' rounding, and the busiest second may hold `ceil(cap) + 1` (worker `EncodePlanner.MostInASecond`, backend `ChangeFrameRateExecutor.AlreadyFits`), so a capped result capped again with `copyWhenSame` is copied. A variable one is capped with a stateful `select` (registers via `st`/`ld`): the first frame is always kept, each kept frame books the next 1/cap, a frame is kept from `min(max(1.5*TB, 1.5 ms), interval/8)` before its booking, and one more than a booking late restarts the bookings from itself. Holds (`EncodePlanner.Holds`, from the counted frame times: the last frame before the end or trim end, and frames under one interval after the previous that stay two or more, at most 800, longest first) go in as a balanced `if(lt(t,…))` tree; in the interval before a hold, a frame is kept only if the hold is still due after its booking, and the hold itself is always kept. `-enc_time_base:v filter` keeps kept frames at their times; `-bf 0` for H.264/H.265, whose reordering across long gaps ended MP4s early; and a `setts` bitstream filter sets the last packet's duration to reach the source picture's end, from the stream's duration, else the last packet's time plus duration, else the file's length when there's no sound (or the trim's end), never a file length set by longer sound, since a dropped frame may have held it and SVT-AV1 sets no packet durations.

### Types

`string`, `number`, `boolean`, `datetime` (UTC), `duration` (ISO 8601), `string[]`, `object` (bounded JSON), and resource types passed as ids:

- **Library resources:** `file`, `folder`, `tag`, `field`, `connection`, and `attachment` (an attachment stored on a file). Core checks ownership on every load.
- **Run-scoped resources:** `content` (a working file) and `working-attachment` (staged text or structured output). They exist only inside the run that created them; a reference from any other run, including a retry's test or another workflow, is rejected as `resource_unavailable`. They can't be stored in fields or outputs that outlive the run.

The two attachment types are never interchangeable: a node that reads text accepts either, but persisting always goes through Save file or Add attachment, which turns a working attachment into a stored one.

### Templates

A template is text with `{{ path | filter: arg }}` placeholders and no logic. Filters: `date: 'format'` (invariant culture, in the run’s time zone), `lower`, `upper`, `slug`, `truncate: n`, `replace: 'a', 'b'`, `default: 'text'`, `optional`, `size`, `join: ', '`. Output is at most 4 KiB. Rendered text is data: a rendered folder path is checked by folder name rules, a rendered URL by outbound HTTP rules.

## Subject and targets

- **The subject is fixed when the run starts and never changes.** In a library run it's the trigger's file. In an intake run it's the reserved primary file (see below), which is `Pending` until the primary Save commits it.
- Saving secondary files never changes the subject.
- Every node that changes a library file has a `target` input, a `file` reference that defaults to `{ "ref": "subject" }`. To tag a secondary file, set `target` to `{ "ref": "steps.keep-untrimmed.file" }`.
- A step whose target is the pending primary file before it's saved fails with `target_pending`. Validation flags this when the primary Save isn't an ancestor of the step.

## Intake workflows

### Upload profiles

Upload profiles decide which uploads go through which intake workflow. Profiles aren't their own objects yet (each API token carries these settings; see [Implementation notes](#implementation-notes)). Workflows need only these settings from them:

| Setting | Values | Default |
| --- | --- | --- |
| Intake | `automatic` (first matching enabled intake workflow, in the user's order), a specific workflow id, or `bypass` (never run intake) | `automatic` |
| Wait for primary save | 0 to 60 seconds | 0 |

- Every API token has a profile; the web app uses the user's default profile. Until profiles exist, each token and the web app behave as the default profile.
- **Explicit assignment fails closed.** If the assigned workflow is disabled, deleted, has no valid published revision, needs an update, or its trigger filters reject the upload, the upload is refused with `409 intake_unavailable` (or `415 intake_rejected` for a filter mismatch) and nothing is stored. ShareX shows the error. An explicit assignment is never silently bypassed.
- `automatic` uses the first enabled intake workflow whose filters match; if none matches, the upload commits as today. That is the only case where an upload with intake configured skips intake.
- `bypass` commits uploads exactly as today.

### From upload to run

1. The upload is streamed to staging, its type detected and hashed, as today.
2. Avenvail resolves the intake workflow from the profile. With none, the upload commits as today.
3. In one transaction: reserve the **primary file** (a `Pending` file with its final id, deletion token and, when requested, share token), create the run with the staged upload as its first working file and the reserved file as its subject, and queue the trigger's step job.
4. Respond. With a profile wait of 0, respond at once. Otherwise wait up to the profile's limit for the primary Save to commit, then respond either way. The response always has the same shape and the same **stable reserved links**; a `state` field says `active` or `pending`.

### Reservation lifecycle

The reserved primary file has its own state, separate from the run's:

| State | Links | Entered from |
| --- | --- | --- |
| `pending` | Processing page; raw links wait, then `503` | Upload (reserve), or `quarantined` when a retry starts |
| `active` | Serve the committed content | `pending` (primary Save), `quarantined` (release) |
| `quarantined` | `404` | `pending` (run ended without primary save, policy `quarantine`, or canceled) |
| `discarded` | `404` for good | `pending` (policy `discard`), `quarantined` (user deletes) |
| `expired` | `404` for good | `quarantined` (quarantine retention ran out) |

- **Every transition is one conditional update** (`UPDATE … WHERE Id = @id AND State = @expected`) in the same transaction as the work it represents: the primary Save's metadata commit, the move into quarantine, the release, the deletion. A transition that finds a different state does nothing and reports the state it found.
- **Concurrent recovery requests** (retry and release clicked twice, or in two tabs) race on that update: the first wins, the other gets `409 reservation_changed` with the current state.
- `active`, `discarded` and `expired` are final. A `discarded` or `expired` reservation is kept as a tombstone, so its id, deletion token and share token are never reused.
- `quarantined` → `pending` happens only when a retry starts; if that retry also ends without a primary save, it returns to `quarantined` with a fresh retention period starting from the original quarantine time (retries don't extend it indefinitely).

### Pending, saved, quarantined

- **The reserved id and links never change.** Whatever happens, they either serve the content the primary Save (or a release) committed, show processing, or answer `404`.
- While `Pending`: the share page shows "processing" and refreshes; raw and direct links wait up to 20 seconds, then answer `503` with `Retry-After`. Pending files are not in library listings, search, folder counts or bulk actions. The owner sees them in the web upload queue (when uploaded from the browser) and in Automations, as the run's reserved file.
- **Never served:** the unprocessed upload, working files and quarantined content are never reachable through file links, share links or the library.

### Primary save

- A Save step with `primary: true` commits content into the reserved primary file instead of creating a new file.
- **Several primary Saves may exist on mutually exclusive paths:** different ports of the same condition or switch, with no path from one primary Save to another. Validation rejects a definition where two primary Saves could both run in one run.
- At runtime the reservation is claimed with the `pending` → `active` update, which also records the committing run and step (`CommittedByStepId`).
- **A retry of the same primary Save** (the same step, a new attempt or a run retry) finds its own operation record and returns the original result: the same file, the same links. It does not count as a second save.
- **A different primary Save step** finding the reservation already `active` fails permanently with `primary_already_saved`. Validation prevents this; the runtime check guards against a validation gap.

### When intake doesn't save the primary file

**An intake run can't succeed without committing its primary reservation.** If every step has finished but the primary file wasn't saved (a branch with no primary Save, a Stop, an `onError: continue` past it), the run is finalized as `failed` with `primary_not_saved`. Whenever an intake run fails without committing the primary file, for that reason or any other, the workflow's `onFailure` applies. **Cancellation is different:** a canceled intake run never applies `save-received`; its content goes to quarantine, or is discarded when the policy is `discard`.

| Policy | Effect |
| --- | --- |
| `quarantine` (default) | The received content moves to private quarantine. The reserved links answer `404`. The run is recoverable. |
| `discard` | The received content is deleted. The reserved links answer `404` for good. |
| `save-received` | The received content is saved unchanged as the primary file. **Must be chosen explicitly**; the editor warns that unprocessed content (EXIF and all) will be stored and served. Never applied on cancellation. |

### Quarantine

- Quarantined content stays on the server's disk under the data directory, outside the library and storage provider, visible only to its owner under Automations > Quarantine and on the run page.
- From there the owner can **retry the run** (same revision only, see [Retrying a failed run](#retrying-a-failed-run)), **release** the received content as the primary file (the stable links start working), download it, or **delete** it. Each is a reservation transition and races safely with the others.
- Quarantine counts toward the staging limits and the per-user quarantine cap (see [Storage accounting](#storage-accounting-and-quotas)). When the quarantine retention period ends, the content is deleted and the reservation becomes `expired`; its links stay `404` for good.
- Backups do not include quarantine; the docs say so.

### Working files

- A working file is staged bytes plus a name and detected type, under the data directory's temp folder.
- Content nodes take a `content` value and return a new one; they never change their input, so branches can share a working file.
- Each new working file's type is detected from its bytes, and it's hashed as it's written, so it isn't read again to hash it.
- Load content on local storage doesn't copy: the working file reads the library blob in place, and the blob isn't deleted while a working file names it. The working item names the blob before anything is read, in a transaction that checks the file is still active, so a permanent delete during the load can't purge it. On storage that can't seek (S3), the file is copied into staging. Loaded files don't count toward the staging limits; copies do.
- Per-run limits: at most 10 working files and 4 times the run's **baseline** in total. The baseline is the received size in an intake run, and in a library run the total size of the content it loaded with Load content, with a floor of 64 MiB in both. A global staging limit covers all runs (see [Limits](#concurrency-and-limits)).
- A step that saves several files stages each one with `StageAsync` and drops it with `DiscardAsync` once it's saved. Staged content counts toward the global staging limit but not the per-run ones, since only one exists at a time. Without room for it, the step fails with `staging_full`, which is retried. Discarding also deletes a stored blob that no file ended up using.

### Save file

Settings: `content`, `name` (literal, reference or template; extension kept by default), `folder` (an id, optionally with `createPath` to create subfolders under that folder), `tags` (ids, or names with `create: true`), `fields` (each with a write mode), `attachments` (each with `onConflict`), `share` (with expiry), `primary`. Outputs: `file`, and `shareUrl` when a link was made.

- Saving uses the upload commit: blob stored, checksum verified, `file.uploaded` written with the run's origin, processors queued.
- On local storage, a step's output is moved into storage instead of copied (it's flushed to disk first), and the working file then reads the stored blob. When the working folder is on another mount than storage, the output is copied to storage's staging folder, flushed, renamed into place and only then deleted, so a crash never leaves it under neither name. Saving the same output again copies it from the stored blob. Received uploads and loaded files are never moved, since quarantine and retries still need them.
- Save is idempotent by operation key (see [Operation idempotency](#operation-idempotency)). When the file a repeated save finds was trashed or deleted since, it fails with `saved_file_gone` instead of saving a copy.

## Library workflows

A library workflow's subject is the file in its trigger event (or the file the user ran it on). Library workflows can also work with content: Load content turns a file into a working file, content nodes transform it, and Save file stores the result as a new file, or with `replace` as the new content of the run's file. There are no file versions yet: the content that was replaced goes to Trash as a file of its own.

## Triggers

| Trigger | Kind | Starts a run when | Trigger data |
| --- | --- | --- | --- |
| File received | intake | An upload resolves to this workflow (see above); filters on MIME type, size, and in `automatic` mode tokens | `content`, `source` |
| Manual | library | The user runs it on files from Files, the inspector or Ctrl+K | `file` |
| File processing completed | library | No processor is queued for an active, non-imported file any more | `file`, `failed`, `waiting` |
| File uploaded | library | A file is saved, before processing | `file` |
| Tag added | library | A tag is added to a file | `file`, `tag` |
| Field changed | library | A field value is set or changed | `file`, `field`, `previous` |
| Moved into folder | library | A file is moved into a folder | `file`, `folder`, `previousFolder` |
| Schedule | library | A scheduled time comes (daily time, interval of at least 5 minutes, or cron, in a time zone) | `scheduledAt`, and `file` when it runs on files |
| Email received | library | A matching email arrives in a mailbox folder | `from`, `fromName`, `to`, `cc`, `subject`, `receivedAt`, `messageId`, `text`, `textTruncated`, `attachmentCount`, `attachments`, `message` (content) |
| Webhook | library | A `POST` to the workflow's secret URL | `body`, `query`, `headers`, `method`, `receivedAt`, and `file` when it runs on files |

- **File processing completed** listens for `file.processed`. The event is added in the transaction that records a processor's outcome (or queues the file, when no processor has anything to do), after the outcome is written. SQLite transactions take the write lock when they begin, so of two processors finishing at once only the later one sees nothing queued, and each round of processing produces one event. The payload carries `blobId`, `failed` (a run failed) and `waiting` (a run waits for a connection), computed over the processors that are installed. A run starts only if the file still has that blob, so content replaced meanwhile waits for its own round; with *Only when complete* (the default) it also needs `failed` and `waiting` false, so a video that waited for a media connection starts it once processed. There is no timeout: media processors may take an hour. Processing again (Run now, regenerate, new content, a backlog after a setting or connection change) is a new round. Imports pass `announce: false`, and later rounds skip files with an `ImportedRecord`. A round a workflow started (Save file, an intake save) stores that run's `origin` on the file (`ProcessingOrigin`), and the event carries it, so the dispatcher's loop and depth checks apply; a person's or an upload's round clears it, and so does a manual request for one processor (Run now, bulk retry or regenerate). Outcomes are recorded only while the attempt is still queued, so a job delivered again after its outcome changes nothing and announces nothing. Sending files computes `failed` and `waiting` from the file's runs.
- Trigger filters reference resources by id (folders, tags, fields, tokens).
- **Schedules and webhooks run on nothing, a named file or a search.** With *Each file a search finds*, one time or request starts one run per matching active file (at most 500, oldest first, skipping files with an unfinished run of the workflow), all under the same event id, so a retry of the `workflow.trigger` job starts nothing twice. A webhook can instead name a file with `fileId`.
- **Schedules** live in `WorkflowSchedules` (next and last time, the revision and the interval anchor), kept in step with enabled schedule workflows by `WorkflowScheduler`, which a hosted service ticks every 30 seconds. A due time queues a `workflow.trigger` job keyed by an event id derived from the workflow and the time. A new revision or re-enabling counts from then; a time missed while the server was down runs once.
- **Webhooks** live in `WorkflowHooks`: one SHA-256 hashed 256-bit secret per workflow, shown once, in the URL `/api/v1/hooks/{secret}`. The endpoint is anonymous and exempt from the CSRF origin check (it carries no ambient credentials), rate limited per URL, caps the body (32 KiB), drops credential headers, and treats a repeated `Idempotency-Key` as the same event.
- **Email received** has no subject file (`IWorkflowTrigger.HasFile` is false): the original message is the run's `message` working file, and validation refuses steps that fall back on the run's file (`subject_missing`). `WorkflowStarter.StartEmailAsync` starts a run on a given revision: it copies the message into the run's working files, reads it from there and applies the filters. Passing an event id makes a repeated delivery a duplicate. `EmailReader` scans the structure first and refuses a message past its limits (size, 1,000 parts, 32 levels, 2 MiB of headers) before parsing it; attachment bodies stay on disk. It never loads anything a message links to, and its errors never quote the message.
- **Mailbox checks** (`Mailboxes.cs`) run as one `mailbox.check` job per connection, so a check signs in once for all its workflows. `EmailCursors` holds each enabled workflow's place in its folder (UIDVALIDITY and UID), and is deleted when the workflow is turned off. Matches go to `PendingEmails` with the published revision, in the transaction that moves the cursor, and are deleted in the transaction that creates their run, so a crash neither loses nor repeats one. The event id comes from the account, folder, UIDVALIDITY and UID, and a unique index on `(WorkflowId, EventId)` for runs without a file is the last guard against two starts. Rows store positions and error codes, never senders, subjects or text. `Mailboxes` holds a connection's next check, refused sign-ins and pause.
- **Mailbox status** (`MailEndpoints.cs`) comes from the same rows. `EmailCursors.MatchedAt` tells a folder where nothing matched from one that can't be read. With an attachment filter it's set only once the downloaded email passes. A paused sign-in counts as over as soon as the connection changes or passes a test (`MailboxScheduler.IsPaused`), before the scheduler clears it. Check now queues the job under the same key as the scheduler, so it never runs beside another check. Retry and Skip change `PendingEmails` only.
- **Previews and tests with a real email** (`MailboxReader.cs`) open their own connection with `EXAMINE` and never touch the cursor. A preview reads headers and `BODYSTRUCTURE` and stores nothing. The id it gives each message holds its UIDVALIDITY, UID, received time and a key of the mailbox and folder, so a test refuses an id after either changed (`test_email_changed`). The test copies the message into the run's working files and skips the filters. Problems reading the mailbox are 422, since some proxies replace the body of a 502.
- **Email Avenvail sends** carries `X-Avenvail-Server` with a random id from `InstanceSettings` (`ConnectionContext.ServerMark`). A connection type that sends email must add it; checks skip messages with this server's id.
- Events gain `source`, `tokenId` and `profileId` on uploads, and `origin` on every event a workflow causes (see [Loops](#loops)).

## Data on files

### Fields

- Users define fields under Settings > Fields: stable id, key, label, and type (text, long text, number, date, yes/no, choice, list of text, link). Renaming a key or label never breaks workflows, which use the id.
- Plugins can declare fields their nodes write; the user adds them with one click.
- Values are shown and edited in the inspector, filter the Files page (`field.<id>=…` in the URL), and are readable in workflows as `subject.fields.<id>`.
- Setting a value writes `file.field-changed`.

**Overwrite policy.** Every field write from a workflow (Set field, Save file's `fields`) has a `mode`:

| Mode | Effect |
| --- | --- |
| `keep-user-values` (default, from the workflow's `fieldWrites` option) | Sets the value unless the current value was set by a person (provenance `user`), in which case the step leaves it and logs it |
| `overwrite` | Always sets the value |
| `if-empty` | Sets the value only if the field is missing or `null` |
| `append` | List fields only: adds values not already present |
| `fail-if-set` | Fails the step with `field_already_set` if the field has a value |

Writing the value a field already has is a no-op and writes no event.

### Attachments

- Named content on a file: kind `text`, `markdown` or `json`, up to 1 MiB, stored as a blob. Text and Markdown are indexed with SQLite FTS5 for search.
- Attachments follow the file: same owner checks, trashed, restored and deleted with it, included in backups.
- **Names are unique per file.** When a step attaches a name that already exists, its `onConflict` decides: `replace` (default; the old content is deleted once the new one is committed), `keep-existing` (the step does nothing and outputs the existing attachment), `rename` (adds " (2)", " (3)" and so on) or `fail` (`attachment_exists`). A retry of the same step finds its operation record instead of conflicting with itself.
- The inspector lists them with copy and download.

### Working attachments

Nodes that produce large text or structured output (OCR of a long page, an AI extraction) return a **working attachment**: a typed reference (`working-attachment`, with kind, content type and size) to content staged with the run. Step outputs stay small. Save file or Add attachment persists it onto a file; otherwise it's deleted with the run's working files. A node reads one through the content API.

### Privacy and provenance

- **Private by default.** Share pages and share-link APIs never expose fields or attachments. A field can be marked "show on share pages"; attachments can't, until there's a reason.
- **Provenance.** Every field value and attachment records where it came from: `user`, `api` (token id), or `workflow` (workflow id, revision, run id, step id, node type and version, plugin release), and when. The inspector shows it ("Set by Sort screenshots, run 12 Nov, 14:02").
- Values written by workflows are not trusted more than user input: they're validated by field type and length like any other write.

## Connections

A connection is an outside service, set up once and used by any number of workflows.

- **Plugins add connection types.** A type has an id, a serializable descriptor (settings schema with secret fields marked, capabilities provided) and an implementation (the client, and a "Test connection" check).
- **Nodes ask for a capability, not a type.** `ai.chat` (messages in, text or JSON out) lets an AI classify node use OpenAI-compatible endpoints (which cover Ollama), Anthropic or a community provider. Capabilities start small (`ai.chat`, `notify`, `http`) and grow as plugins need them.
- **Capabilities have features.** A capability defines optional features, such as `image-input` and `structured-output` for `ai.chat`. A connection type declares which features it can provide, and a connection records which it actually provides for its configured model (filled by "Test connection", editable by the user). A node declares the features it requires (`ai.chat` with `image-input` and `structured-output` for image classification). The connection picker only offers connections with every required feature, validation reports `connection_missing_feature`, and the executor gets the feature set at runtime in case the connection changed since publishing.
- **Secrets** are encrypted with ASP.NET Data Protection, never shown after saving, decrypted only for the step using them, never stored in execution data or history, and redacted from logs, errors and outputs.
- **What the encryption protects.** By default the key ring lives in the data directory next to the database, so encryption protects secrets from a leaked database file, log or export, but **not** from anyone who has the whole data directory or a full backup. The docs say so plainly. Administrators can protect the key ring with a certificate or key kept outside the data directory (`Avenvail:Secrets:KeyProtection`, for example a certificate file mounted read-only or an environment variable). A backup then needs that key to restore connections; without it, restored connections ask for their secrets again and everything else restores normally.
- **Scope.** Connections belong to a user. Administrators can create shared connections (a house Ollama server) and choose which users may use them; users never see their secrets. A connection can also be limited to specific workflows.
- **Usage limits** per connection: requests per minute, concurrent requests, and an optional daily cap on requests. AI connections may add a daily token cap. A step that hits a limit waits (state `waiting`, without using an attempt) rather than failing, until its run lifetime runs out.
- **Dependencies are tracked.** Publishing records which connections each revision uses. Deleting a connection that an enabled workflow's published revision uses is refused with the list of workflows; disabling them first allows it. Runs already in progress fail the affected step with `connection_unavailable`.
- **Changes apply to future steps.** Each connection has a revision number; step runs record the connection id and revision they used. Editing a connection doesn't affect steps already finished.
- **What leaves the server is visible.** A connection states its endpoint and whether it is local. Nodes that send file content or text out say so in the editor.
- Exports replace connections with placeholders; an import opens as a draft listing the connections, nodes and resources it needs. Built: workflow templates (below).

## Nodes

### Kinds and declarations

| Kind | Does | Examples |
| --- | --- | --- |
| `trigger` | Starts runs | File received, manual, file ready |
| `condition` | Picks the next port | Condition, switch |
| `transform` | Computes values | Set values, AI classify, OCR |
| `content` | Makes a new working file | Remove image metadata, crop, convert |
| `action` | Changes Avenvail or the outside world | Save file, tag, move, share, webhook |
| `control` | Changes how the run proceeds | Wait, stop |

Every node also declares these, separately, because they answer different questions:

| Declaration | Values | Used for |
| --- | --- | --- |
| Internal mutation | yes or no | Changes Avenvail through core services (test workspace, file locks) |
| External processing | yes or no | Sends work to an outside service to compute something (AI, OCR, a conversion API) |
| Data transmitted | none, metadata, text, file content | What leaves the server; shown in the editor ("sends the image to …") |
| External mutation | yes or no | Changes something outside Avenvail (posts a message, calls a webhook that acts) |
| Cost | none, possible | May incur charges with the provider; shown in the editor and test mode |
| Retry safety | `safe`, `keyed`, `unsafe` | What a repeat can do (below) |

- **Retry safety:** `safe` (repeating has no further effect: pure nodes, core actions, and external processing that changes nothing outside), `keyed` (an external mutation sent with the idempotency key; it is only deduplicated **if the receiving service honors the key**, which Avenvail can't verify, so the editor says "safe only if the receiver ignores repeated keys"), or `unsafe` (an external mutation that may happen twice).
- **Unsafe steps with an uncertain outcome stop.** An unsafe executor calls `step.BeginExternal()` immediately before the call that has the effect; Avenvail persists that mark before the request goes out. If an attempt ends after the mark without a recorded result (crash, lease loss, timeout, unexpected exception), the outcome is uncertain: the step enters `needs_confirmation` and the run `needs_attention`. Nothing retries until the owner chooses **Retry** (accepting a possible duplicate), **Mark as done** (supplying no outputs, so downstream optional inputs are missing), or **Fail**. Failures before the mark retry normally.
- **Resource class:** `light`, `cpu`, `io`, `external` or `ai`, for concurrency limits.
- **Category** for the editor's node picker, from a fixed list by what the user wants to do: Triggers, Files and folders, Images, Video and audio, AI and text, Data and fields, Logic and flow, Share and notify, Storage and libraries.
- **Details** (optional): more on how the node behaves, shown with its settings but not in the picker, so the description stays one or two lines.
- **Suggested next** (optional): by port, ids of nodes that often follow it, suggested first when a step is added after that port. Never for the error port.
- **Aliases** and **keywords** (optional) that the node picker searches along with the name, description and category.
- **Workflow kinds** it may be used in, whether it is for administrators only, timeout (default 2 minutes, at most 10), the fields it may write, and required capability features.

### Descriptor and executor

A node type is two parts, kept separate:

- **Descriptor:** serializable data. Id, major version, kind, category, the declarations above, resource class, name, description, Lucide icon name, settings schema (with required, nullable and advanced markers), outputs with types, ports (fixed, or a rule such as "one per switch case plus `default`"), required capabilities and features, workflow kinds, limits. Descriptors are served to the editor and validated without creating an executor, and are the same shape an external worker will publish later.
- **Executor:** the implementation, resolved per step from a fresh dependency injection scope.

```csharp
public void Configure(IAvenvailPluginBuilder plugin)
{
    plugin.AddNode<RenameDescriptor, RenameExecutor>();
}

public sealed class RenameDescriptor : NodeDescriptor<RenameDescriptor.Settings>
{
    public sealed record Settings(
        [property: Bindable, Required, MaxLength(255)] string Name,
        [property: Bindable] FileRef? Target,
        bool KeepExtension = true);

    public override string Id => "avenvail.core.rename";
    public override int Version => 1;
    public override NodeKind Kind => NodeKind.Action;
    public override NodeCategory Category => NodeCategory.Files;
    public override bool InternalMutation => true;
    public override RetrySafety RetrySafety => RetrySafety.Safe;
    public override string Name => "Rename";
    public override string Icon => "i-lucide-pencil";
    public override IReadOnlyList<NodeOutput> Outputs => [new("name", WorkflowType.String)];
}

public sealed class RenameExecutor : INodeExecutor<RenameDescriptor.Settings>
{
    public async Task<NodeResult> ExecuteAsync(NodeContext<RenameDescriptor.Settings> step, CancellationToken ct)
    {
        var target = step.Settings.Target ?? step.Subject;
        var file = await step.Files.RenameAsync(target, step.Settings.Name, step.Settings.KeepExtension, ct);
        return NodeResult.Next(new { name = file.Name });
    }
}
```

`NodeDescriptor<TSettings>` generates the JSON Schema from the settings record and its attributes (labels, help, enums, ranges, lengths, `Required`, `Bindable`, `Multiline`, and pickers for folders, tags, fields, tokens and connections by capability). Only a documented subset of JSON Schema is supported, so every schema renders as a form.

### Versions

- **Node major version** (`Version`): raised when settings, outputs or ports change incompatibly. Compatible additions keep it.
- **Plugin release version:** every plugin reports a semantic version (from its assembly's informational version). Step runs record the plugin id, plugin release, node id and node major version that actually ran.
- **No silent upgrades.** A revision runs only with the node major version it pinned. If that version is no longer registered, the step fails with `node_version_unavailable` and the workflow is marked "needs update". A plugin may provide `UpgradeSettings(fromVersion, settings)`; the editor uses it to produce an upgraded **draft**, which the user reviews and publishes.
- A plugin can keep registering an old major version alongside the new one to keep old revisions running.

### What Avenvail gives an executor

`NodeContext<TSettings>`:

- `RunId`, `StepId`, `Attempt`, `IdempotencyKey` (`{runId}:{stepId}`, the same on every attempt), `DryRun`, `OwnerId`, `Deadline`, `Settings` (resolved).
- `Subject`: the run's subject reference.
- `Content`: opens `content`, `working-attachment` and `attachment` values as streams; creates working files and working attachments, enforcing limits.
- `Files`: the library API, scoped to the owner. Reads files, fields and attachments; performs core actions (save, tag, untag, set field, attach, move, create folder path, rename, share, trash). Each action checks ownership and state, runs in a transaction fenced by the job's lease and the run's cancellation flag, is idempotent by operation key, takes the target file's mutation lock, and writes events with the run's origin. In tests it reads and writes the test workspace instead.
- `Connections`: resolves a connection by capability after checking scope and usage limits.
- `Http()`: an `HttpClient` that enforces the outbound rules.
- `BeginExternal()`: persists the mark that an external mutation is about to happen (required for unsafe nodes, see above).
- `Log(message)`: up to 8 KiB per step.
- `Services`: the job's scope.

Executors return `NodeResult.Next(outputs)`, `NodeResult.ToPort(name, outputs)`, `NodeResult.Wait(until, outputs)` or `NodeResult.Stop(reason)`. Outputs are checked against the descriptor and limited to 64 KiB; larger results go in working attachments. Failures throw `NodeException(code, message, retryable)`. An unexpected exception is retryable for `safe` and `keyed` steps, and for `unsafe` steps that hadn't called `BeginExternal()`; after that mark it makes the outcome uncertain (see above). `input_missing`, validation and permission errors are never retryable. Content executors must protect themselves against hostile input like file processors do.

### Built-in nodes

Core nodes are in a `avenvail.core` plugin, image nodes extend `avenvail.images`, and Discord, HTTP and AI are separate plugins so they read as community-style examples. Delivery steps refer to [Delivery](#delivery).

| Node | Kind | Settings → outputs | Delivery step |
| --- | --- | --- | --- |
| Manual, file processing completed, file uploaded, tag added, field changed, moved into folder | trigger | Filters → `file` | 2 |
| Condition | condition | Rules (`all`/`any`, one level of groups) → `true`, `false` | 3 |
| Switch | condition | Value, ordered cases → one port per case, `default` | 3 |
| Check if file exists | condition | Target or content → `yes`/`no`, `duplicate`, `count`, `original`; compares Blob SHA-256 with the owner's active files, never the run's own file | — |
| Set values | transform | Named values → those values | 2 |
| Generate value | transform | Random text, number, UUID or pick from a list → `value` | — |
| Rename | action | Target, name, keep extension → `name` | 2 |
| Add tags, remove tags | action | Target, tag ids (or names with create) → `tags` | 2 |
| Move to folder | action | Target, folder id, optional `createPath` → `folder` | 2 |
| Create share link | action | Target, expiry → `url`, `expiresAt` | 2 |
| Move to trash | action | Target | 2 |
| Wait | control | Duration or until a time | 2 |
| Stop | control | Reason | 2 |
| File received | trigger | Filters → `content` | 8 |
| Save file | action | See [Save file](#save-file) → `file`, `shareUrl` | 8 |
| Load content | transform | Target → `content` | 8 |
| Remove image metadata, auto-crop, resize, convert, compress (`avenvail.images`) | content | Content and options → `content` | 8 |
| Set field, add attachment | action | Target, field id or attachment name, value → value | 9 |
| Send webhook (`avenvail.core.send-webhook`, `http` capability) | action, unsafe (keyed when the connection has the `deduplicates` feature) | Connection, body, method, path → `status`, `response`, `deliveryId` | 9 |
| Send notification (`avenvail.core.notify`, `notify` capability; Discord in `avenvail.discord`, Telegram and Slack in `avenvail.chat`) | action, unsafe | Connection, message, title, link → `messageId` | 9 |
| Post file (`avenvail.core.post-file`, `notify` capability with the `attachments` feature) | action, unsafe | Connection, caption, file or content → `messageId` | 9 |
| AI classify, AI extract (`avenvail.ai`) | transform | `ai.chat` connection, content or text, categories or fields → `category`, `confidence`, `description`, values; large text as working attachments | 9 |
| OCR (`avenvail.ocr`, sidecar or hosted service) | transform | Content, language → `text` (working attachment), `confidence` | 9 |
| Upload to Immich, Add to Immich album (`avenvail.immich`, own `avenvail.immich.photos` capability) | action, keyed unless it may create an album | Connection, album name (created when missing), favorite, keep or trash, link field, file or content → `assetId`, `duplicate`, `url`, `albumId` | later |
| Send to Paperless (`avenvail.paperless`, own `avenvail.paperless.documents` capability) | action, unsafe | Connection, title, date, correspondent, document type and tag names (created when missing), wait, link field, file or content → `status`, `documentId`, `url`, `taskId` | later |
| Copy to WebDAV, Move to WebDAV (`avenvail.webdav`, own `avenvail.webdav.files` capability) | action, keyed when replacing or leaving a taken name | Connection, folder and name templates, conflict, file or content → `path`, `url`, `written` | later |
| Copy to S3, Move to S3 (`avenvail.s3`, own `avenvail.s3.objects` capability) | action, keyed when replacing or leaving a taken key | Connection, folder and name templates, conflict, file or content → `key`, `bucket`, `url`, `written`. Signs with SigV4 and `UNSIGNED-PAYLOAD` over the connection's guarded `HttpClient`, never the storage SDK | later |
| Call Home Assistant, Get camera snapshot (`avenvail.homeassistant`, own `avenvail.homeassistant.api` capability) | action, unsafe; content | Connection, action and entities or event type, JSON data, return response → `changed`, `response` or `eventType`; camera entity id → `image`, `camera`, `cameraName`, `takenAt` | later |

Conditions on types: strings (equals, contains, starts and ends with, glob, regex with the non-backtracking engine and a 50 ms limit), numbers and dates (comparisons, between, older or newer than), lists (contains, any, all), booleans, files and content (MIME type, category, folder, tag, field, attachment), and for all types `exists`, `is null`, `is empty`. String comparisons are case-insensitive unless the rule says otherwise.

## Branching

- **Dependencies come from edges only.** A step's dependencies are its incoming edges; JSON order never matters.
- A finished step **activates** the edges leaving the port it chose and **settles** all its outgoing edges.
- **A step becomes ready when all its incoming edges are settled and at least one is activated.** If all are settled and none is activated, the step is **skipped**, and its outgoing edges are settled without being activated. Skips propagate down the graph this way.
- **Joins:** a step with several incoming edges runs once, after every incoming branch has either reached it or been skipped.
- **One active step per run.** When several steps are ready, the next is chosen by topological depth, then by step id, so a run's order never depends on timing or JSON layout. Only that step is queued (see [One job per step](#one-job-per-step)).
- A run's steps reach final states when no step is ready, running, retrying, waiting or needing confirmation.

## Execution

### From event to run

- **Intake:** inside the upload commit (see [From upload to run](#from-upload-to-run)).
- **Library:** core writes an outbox event in the same transaction as the change. The dispatcher queues a `workflow.dispatch` job for events that have enabled listeners. That job checks each listening workflow's trigger filter and loop rules, then inserts the run and queues its first step in one transaction. A unique index on (workflow, event id) makes a repeated dispatch start nothing.
- Disabled workflows, disabled owners and events about trashed or deleted files start nothing.

### One job per step

Every step execution is one `workflow.step` job, payload `{ runId, stepId }`. Steps are never batched into a shared job; batching is a possible later optimization that the contract doesn't depend on.

- **At most one step job per run exists at a time.** Its dedup key is `wf-run:{runId}`, and the queue's unique index (one queued or running job per key) enforces it.
- **Handing over the key is atomic.** When a step finishes, one bookkeeping transaction marks the current job `Succeeded` (which takes it out of the unique index), records the step, picks the next ready step deterministically and inserts its job under the same key. If the transaction fails or the fence rejects it, nothing changes and the current job is retried or taken over as usual. Rescheduling (above) keeps the same job row instead of inserting a new one. Other ready steps stay `ready` in the run's own tables, not in the queue.
- The handler:
  1. Loads the run and revision; stops if the run is final or has a cancellation request (see [Cancellation](#cancellation)).
  2. Resolves settings from ancestor outputs (`input_missing`, `input_null` where required values are absent).
  3. Checks resource-class, per-node and connection limits and file locks; if any is busy, reschedules the same job without using an attempt.
  4. Runs the executor with the timeout, a cancellation token, and the job's lease token in its context.
  5. Records the result in one fenced transaction: the step run, edge activation and skips, the next step's job, or the run's final state.

### Lease fencing

Every transaction a step makes is fenced, not only the final one. The context carries the job id and the lease token it claimed with. Each core action (`Files`, `Content` commits, operation records, step results) runs in a transaction whose first statement is:

```sql
UPDATE Jobs SET LeaseExpiresAt = LeaseExpiresAt
WHERE Id = @job AND LeaseToken = @token AND State = 'Running' AND LeaseExpiresAt > @now
```

If it changes no row, the worker lost its lease (another worker may have taken it, or it simply expired): the transaction rolls back, the action throws `LeaseLostException`, and the executor's cancellation token fires. A worker that lost its lease can't change files, record operations or advance the run.

There are two kinds of fenced transaction:

- **Mutation transactions** are the step's effects: core actions, operation records, content commits. They check the lease **and** that the run has no cancellation request (`CancelRequestedAt IS NULL`), so a canceled run can't make new changes.
- **Bookkeeping transactions** are the engine's own: recording a step's result, settling edges, queueing the next step, finalizing the run, moving intake content to quarantine, and rescheduling. They check the lease but **not** cancellation, so a cancellation request never blocks its own finalization or quarantine handling.

**Storage operations can't join a SQLite transaction,** so they use the staging and reservation pattern from ADR 0007:

1. Write the object under a new, unique key, outside the transaction.
2. Commit the metadata (blob row, file row or attachment row, reservation transition, operation record) in one fenced transaction.
3. If the commit fails or the fence rejects it, delete the object immediately (best effort). The storage reconciler removes any object without a committed blob row, as it does for uploads today.

An object never becomes visible before its metadata commits, and a retried attempt writes a new object rather than reusing one an earlier attempt may have left behind. Deleting objects (replaced attachments, discarded quarantine) happens only after the metadata change commits, through the existing pending-delete path.

### Wait

`NodeResult.Wait(until)` records the step as `waiting` with `ResumeAt = until`, and **reschedules the same logical step job**: the job returns to `Queued` with `DueAt = until`, keeps its dedup key and id, and doesn't use an attempt. No worker is held while waiting. After a restart, the job is simply a queued job with a due time.

Several things reschedule a step job, and each records a **continuation reason** on the step run:

| Reason | Set by | When the job runs again |
| --- | --- | --- |
| `wait` | A Wait result from the executor | The step completes with its stored outputs **without calling the executor**. |
| `retry` | A failed attempt with attempts left | The executor runs again (a new attempt). |
| `resource` | A resource-class or per-node limit was full | The executor runs (same attempt). |
| `rate-limit` | A connection usage limit was reached | The executor runs (same attempt). |
| `file-lock` | The target file was locked | The executor runs (same attempt). |

Only `wait` skips the executor. The reason is cleared when the step next starts.

### Cancellation

- **Requests are persisted.** Canceling sets `CancelRequestedAt` on the run (and the run shows `canceling`). It is never only an in-memory signal.
- **Prompt for idle runs.** If the run's step job is queued (including runs that are `waiting` or `retrying` with a future due time), the cancel request's own transaction retires that job and finalizes the run as `canceled` right away; it doesn't wait for the due time.
- **Cooperative for running steps.** A running step's cancellation token fires within one lease renewal interval (renewal reads the flag). The executor should stop; if it ignores the token, its next mutation transaction is rejected. The engine then finalizes the run in a bookkeeping transaction.
- **Races.** A mutation that committed before the request was observed stays committed. Cancellation never rolls back committed effects: saved files, tags, moves, shares and external calls remain, and the run page lists them under "Done before cancel". A step whose mutation committed is recorded as succeeded even if cancellation arrived during it.
- **Intake.** If the primary file was already saved, cancel stops the remaining steps and the file stays `active`. If it wasn't, the reservation goes to `quarantined` (or `discarded` when the policy is `discard`). Cancel never applies `save-received`, so it never publishes the unprocessed original.
- A canceled run ends `canceled` once its step job (if any) has stopped.

### States

| Run state | Meaning |
| --- | --- |
| `queued` | Created; no step started yet, or held by the workflow's concurrency limit. |
| `running` | A step job is running or queued to run now. |
| `retrying` | The active step failed an attempt and is scheduled to try again. |
| `waiting` | The active step is in a Wait (or waiting on a usage limit). |
| `needs_attention` | An unsafe step's outcome is uncertain and needs the owner's confirmation. |
| `canceling` | Cancellation was requested; the active step hasn't stopped yet. |
| `succeeded` | Every reached step succeeded. |
| `completed_with_errors` | The run finished, but at least one step failed with `onError: continue` or `route`. |
| `failed` | A step failed with `onError: fail`, or the run hit its execution lifetime. Intake runs also record their outcome (`quarantined`, `discarded`, `saved_received`). |
| `canceled` | Canceled by the owner, by disabling with cancel, or because the subject was trashed or deleted. |

Step runs are `pending`, `ready`, `running`, `retrying`, `waiting`, `needs_confirmation`, `succeeded`, `failed`, `skipped` or `canceled`.

### Concurrency and limits

Runs are counted by what they're doing, so waiting runs don't block active work:

- **Executing:** the run's step job is running.
- **Queued:** the run's step job is due and waiting for a worker.
- **Waiting:** in a Wait, a retry backoff, `needs_attention`, or held by a limit.

| Limit | Applies to | Default | Setting |
| --- | --- | --- | --- |
| Per workflow | Executing + queued runs | 4 | Per workflow (`maxConcurrentRuns`) |
| Per user | Executing + queued runs | 20 | `Avenvail:Workflows:MaxActiveRunsPerUser` |
| Per user | Open runs of any kind, including waiting | 1,000 | `MaxOpenRunsPerUser`; beyond it new library runs aren't started and the skipped event is logged |
| Steps executed per run | | 200 | Fixed |
| Execution lifetime, intake | From reservation to final state | 1 hour | `IntakeExecutionLifetime` |
| Execution lifetime, library | From start to final state, including waits | 30 days | `LibraryExecutionLifetime` |
| Step timeout | | 2 minutes, nodes may declare up to 10 | Per node |
| Step outputs | | 64 KiB | Fixed |
| Working files per run | | 10, and 4 times the baseline | `MaxWorkingFiles`, `MaxWorkingBytesFactor` |
| Global staging | Working items, quarantine, test previews, upload sessions | 10 GiB, and 5% of the disk kept free | `MaxStagingBytes`, `MinFreeDiskPercent` |
| Staging per user | Same, per owner | 2 GiB | `MaxStagingBytesPerUser` |
| Resource classes | Executing steps | `light` 8, `cpu` half the cores (at least 1), `io` 4, `external` 4, `ai` 1 | `Concurrency:{class}` |
| Chain depth | | 3 | `MaxChainDepth` |

- **Fair scheduling.** Intake step jobs are preferred over library step jobs, but not strictly: when both are due, at least one claim in four goes to a library job (`LibraryClaimShare`, default 25%). Sustained intake can't starve library workflows, and library work can't delay uploads by more than that share.
- When staging (global or per user) is full, new uploads are refused with `507 storage_full` as today; intake never silently bypasses a workflow.
- Resource-class limits, priorities and the fair share are new in the job queue (ADR 0009 amendment).

### Storage accounting and quotas

Per-user quotas aren't built yet (B07). The categories are defined now so they plug in without changes to the engine:

| Category | Counts toward | When |
| --- | --- | --- |
| Pending reservation | User quota (reserved) | Reserved at upload for the received size; converted to committed usage by the primary Save's actual size, released on `discarded` or `expired` |
| Committed files | User quota | Primary and secondary Saves; a secondary Save that would exceed the quota fails with `quota_exceeded` (permanent) |
| Stored attachments | User quota | When committed |
| Working items and test previews | Staging limits only | While they exist |
| Quarantine | Staging limits, and a per-user quarantine cap (`MaxQuarantineBytesPerUser`, 1 GiB) | **Reserved at upload** for workflows whose policy is `quarantine`: the received size is reserved against the quarantine cap and global staging before the run starts. If it can't be reserved, the upload is refused with `507 quarantine_full` and nothing is stored. The reservation is released when the primary file commits or the content is discarded, and becomes real usage if the content is quarantined. Quarantine never silently falls back to `discard`. |

Until quotas ship, only the staging and quarantine limits are enforced.

### Simultaneous changes to the same file

Several workflows (and the user) may change the same file at once.

- **Mutation lock per file.** Core actions on a file take a short database lease on that file (`FileLocks`, holder = step job, expires with the job's lease). A step that finds the file locked reschedules itself a few seconds later without using an attempt. Reads never wait.
- **Each action applies to the current state** inside one fenced transaction with the file's `Revision` check, and bumps `Revision`. Additive actions (add tag, append to a list field) merge; replacing actions (rename, move, set field with `overwrite`) are last-commit-wins, and the event records the previous value so history shows who changed what.
- A step records the file revision it saw and the revision it produced, so history can show interleaving.
- User edits in the web app use the same revision checks, so a user and a workflow never silently overwrite each other mid-transaction.

### Loops

- Every event caused by a step carries `origin`: workflow id, run id, depth and **ancestry** (the ids of every workflow in the chain that led here).
- A workflow never starts from an event whose ancestry includes itself. This stops direct loops (A → A) and indirect ones (A → B → A).
- Depth is also capped (default 3), and an event at the maximum depth starts nothing. The would-be run is logged on the causing run.
- Files saved by an intake run carry that run's origin, so library workflows they start have depth 1 and the intake workflow in their ancestry.
- Core actions that change nothing write no event.

### Changing workflows during runs

- Publishing creates a new revision; running runs keep theirs.
- Disabling stops new runs; running runs finish unless the owner chooses to cancel them.
- Deleting a workflow cancels its runs; their history stays until retention removes it.
- Deleting a user deletes their workflows, drafts, runs, connections, fields, quarantine and working items.

## Idempotency and retries

### Operation idempotency

Every internal mutation a step makes is an **operation** with a key: `{runId}:{stepId}:{operation}` (for example `…:save`, `…:share`, `…:folder:{folderId}/2026-11`). Core records the operation and its result in `WorkflowOperations` **in the same fenced transaction as the mutation**. A repeated attempt, or the same step in a run retry, finds the record and returns the original result instead of acting again. This makes Save file, Create share link and folder creation take effect once, not just "check before acting". Operation records are execution data and live as long as the run's execution data.

### Retries

- Each step retries on its own with its node's retry policy (attempts and backoff, overridable per step, with jitter from the queue). Steps that succeeded never run again within a run.
- Timeouts, network failures, `5xx`, `429`, storage errors and lost leases retry. Invalid settings, `input_missing`, `input_null`, permission failures, missing resources and other `4xx` responses don't. Unexpected exceptions follow the rule in [What Avenvail gives an executor](#what-avenvail-gives-an-executor).
- **External side effects.** Keyed nodes send the idempotency key (`Avenvail-Delivery: <key>` and `Avenvail-Attempt: <n>` on webhooks); duplicates are dropped only if the receiver honors the key. A generic webhook is **unsafe by default**; it is treated as keyed only when its connection is explicitly marked "Receiver deduplicates by `Avenvail-Delivery`". Unsafe nodes with an uncertain outcome stop for confirmation instead of retrying.

### Retrying a failed run

Initially only runs in the final `failed` state can be retried (not `completed_with_errors` or `canceled`), and only while their execution data is retained.

1. **Requirements:** the run's revision (always kept), trigger data, the outputs of every succeeded step, operation records, and any working items those outputs reference. If a referenced working item has expired, retry is refused with `retry_data_expired`.
2. **Preserved:** every `succeeded` step keeps its state, outputs, chosen port and operation records. They don't run again.
3. **Reset:** the failed step and every step that isn't `succeeded` (failed, canceled, skipped, pending) return to `pending`, and all edges are recomputed from scratch: edges from preserved steps are re-settled from their recorded ports, and readiness and skips are evaluated again from there. A step skipped last time may run this time if its inputs now resolve differently (they can't for preserved steps, so in practice only steps downstream of the failed one change).
4. **Operation identity:** keys are `{runId}:{stepId}:{operation}` with no attempt number, so an operation the failed step committed before failing is found and reused, not repeated.
5. The run gets a new retry number, returns to `running` (an intake run's reservation goes `quarantined` → `pending`), and queues the first ready step. History keeps each retry's attempts.
6. **A fresh, bounded deadline.** The retry gets a new execution deadline (the kind's execution lifetime, from the moment of the retry), so a retry of an old run isn't immediately out of time. This doesn't extend quarantine: quarantine retention still counts from the first time the content was quarantined, and an intake retry that is still running when quarantine retention ends is canceled and its content expires.

**Re-run** is different: a new run on the latest published revision with the same trigger data. For now it is **library only**. Re-running an intake run against a newer revision would need the reservation and the quarantined content to move to a new run, which the first implementation doesn't support; quarantined content can be retried on its own revision or released. Re-run for intake can come later, once reservation transfer and run-scoped content ownership are implemented.

### Errors

Per step, `onError`:

- `fail` (default): the run fails, remaining steps are canceled; intake runs apply `onFailure`.
- `continue`: the step is failed, its outputs are missing (not null), and the run continues through `next`. The run ends `completed_with_errors`.
- `route`: the step gains an `error` port with `steps.<id>.error.code` and `.message`. The run ends `completed_with_errors`.

## Testing

"Test" runs a **snapshot of the draft**: when a test starts, the draft is validated and copied into an immutable test definition stored with the test run. Editing the draft during a test doesn't affect it, and the test's results always match the definition they ran. Tests run on a library file for library workflows, or an uploaded or chosen sample file for intake workflows.

- **Test workspace.** A test run gets a private, run-scoped overlay of the owner's library. Internal mutations write to the overlay instead of the library: a test rename changes the file's name in the overlay, a test Save creates a virtual file there, a test move changes its folder. Later test steps read through the overlay, so they see the simulated results. Nothing is committed to the library, no events are written, no other workflows start, and the overlay is discarded at the end.
- **Two separate switches for the outside world,** both off by default:
  - *Run external processing:* nodes that send data out to compute something (AI, OCR, conversion services) really call their connection, so later steps get real results. The editor shows what data will be sent and whether it may cost money.
  - *Perform external mutations:* nodes that change something outside (post to Discord, call a webhook) really do it. Otherwise they return what they would have sent.
- Content steps run for real on working files. Their outputs are kept as **test previews** for 1 hour after the test ends (`TestPreviewRetention`), so the editor can show each step's before and after, then deleted.
- Test runs appear in history marked as tests and are pruned with succeeded runs.

## Run history

### Execution data and history are separate

- **Execution data** is what the engine needs to run, recover and retry: trigger data, full step outputs, chosen ports, operation records, working items, `BeginExternal` marks, file revisions. It is never redacted or truncated (secrets aside, which are never stored at all), is not shown to users directly, and is kept until the run is final **and** past its recovery period. It is the only thing retries and crash recovery read.
- **History** is what people see: a projection written from execution data when each step finishes, with the workflow's history mode and redaction applied. Minimal history, truncation of sensitive outputs and history deletion change only history; they never touch execution data, so they can't break recovery or retries.

### What's shown

- **Automations page:** intake workflows in priority order, then library workflows, each with trigger, enabled switch, draft status, last run and recent failures. Also Quarantine and Connections.
- **Workflow page:** the canvas and a Runs tab with filters by state.
- **Run page:** the graph with each step's state, chosen port, attempts, timing, versions (node, plugin release, connection revision), resolved settings, outputs, file revisions seen and produced, and log, as the history mode allows. Retry, Re-run and Cancel; Confirm for steps needing confirmation; Release and Delete for quarantined intake runs.
- **Inspector:** a file's runs, including the intake run that saved it, and field and attachment provenance.
- **Operations:** failed workflow steps appear with other failed jobs, linked to their run.

### Retention

Separate settings with separate defaults:

| What | Default | Setting |
| --- | --- | --- |
| Working items after a run succeeds, completes with errors or is canceled | Deleted at once (quarantine aside) | |
| Execution data and working items after a run **fails** (intake or library) | Kept for the recovery period | `Avenvail:Workflows:RecoveryPeriod`, 14 days |
| Execution data after any other final state | 24 hours | `ExecutionDataRetention` |
| Quarantine | 14 days from first quarantine | `QuarantineRetention` |
| Test previews | 1 hour | `TestPreviewRetention` |
| History, succeeded runs and tests | 30 days | `SucceededHistoryRetention` |
| History, failed, canceled or completed with errors | 90 days | `FailedHistoryRetention` |
| Execution lifetime | 1 hour intake, 30 days library | See [Limits](#concurrency-and-limits) |

A recurring job enforces all of them. Files, fields and attachments a run created are never affected by any of these.

### Redaction and privacy

- Each workflow's `history` option chooses how much history to keep: `standard` (states, timing, outputs and logs), `minimal` (states, timing and error codes only; no outputs, settings, logs or error messages, which can quote what a step worked on) or `failures` (outputs and logs only for failed steps). Without the option it is `standard`, or `minimal` when the trigger is Email received.
- Output fields a descriptor marks `Sensitive` (OCR text, AI descriptions, webhook bodies, emails) are truncated to 512 characters in history even in `standard`. Execution data keeps them in full until it expires.
- Secrets are never stored; credential-bearing values are redacted (see [Outbound HTTP](#outbound-http)).
- The owner can delete any run's history; execution data stays until its own retention ends, so a failed run can still be retried (the run page then shows only states).
- Deleting a file removes its name and previews from history (ids remain).
- Administrators see failed workflow jobs in Operations with error codes but not other users' outputs or logs.

## Security

### Trust

Plugins are compiled in and run with the server's trust (ADR 0010). Review is the control, and the contract makes the safe path the easy one:

- Executors reach files, content and connections only through `NodeContext`, which is owner-scoped and enforces the API's checks. Reaching for the database directly is a review failure.
- No user-supplied code, expressions or scripts. Templates have no logic.
- Descriptors are data; forms are generated from schemas. Plugins can't inject HTML, scripts or images into the editor.
- Text from files and models (OCR, AI output) is data. It is never used as a URL, path, credential or share setting without the same checks as user input. AI classification returns one of the user's listed categories or `Other`.

### Access

- Every user can create workflows for their own files; runs act as the owner. Administrators can't see or run other users' workflows.
- Administrator-only nodes run only while the owner is an administrator.
- Every resource reference (file, folder, tag, field, connection, workflow) is checked against the owner at publish and again at execution. A reference that stops being accessible fails the step with `resource_unavailable`.
- Quarantine, working files and test overlays are visible only to their owner.

### Outbound HTTP

`NodeContext.Http()` is the only supported route to the network:

- `http` and `https`, redirects at most 3 times with every hop re-checked. A redirect from `https` to `http` is refused.
- **Credentials don't follow redirects across origins.** When a redirect changes scheme, host or port, `Authorization`, `Cookie`, `Proxy-Authorization` and every header a connection supplied are removed before following it, and connection-supplied query parameters are not carried over.
- **Credential-bearing values are redacted** everywhere they could be recorded (execution data, history, logs, errors): URL user info, connection secrets wherever they appear (including webhook URLs that are themselves secrets, such as Discord's), query parameters marked secret, and the `Authorization`, `Cookie`, `Set-Cookie`, `Proxy-Authorization` and `X-Api-Key` headers.
- Private, loopback, link-local and metadata addresses are refused after DNS resolution (and on each connect, against DNS rebinding), unless an administrator allows them globally (`AllowPrivateNetworks`), by host (`AllowedHosts`), or on a shared connection.
- 10 second timeout (AI connections up to 5 minutes), 1 MiB responses, 256 KiB request bodies unless the node explicitly sends file content, fixed `User-Agent`.
- Connection types that store files set `MaxUploadBytes` and send `Outbound.FileContent` bodies (or multipart parts), which stream without the 32 MiB buffer and get one extra second per 256 KiB. Library files are read in place through `IWorkflowContent.OpenFileAsync`, never staged.
- Sending file content out is an explicit, visible node setting.

### Files

- Content steps make working files; Save makes files. Only Save file with `replace` changes a library file's content: the file keeps its row, and its previous content moves to a new file in Trash.
- Folder paths from `createPath` are created under the chosen folder id only, checked with folder name rules, without `..` or empty segments, at most 8 levels.
- Actions on a trashed or deleted target fail with `resource_unavailable`; a trashed or deleted subject cancels the run.

## Data model

| Table | Columns |
| --- | --- |
| `Workflows` | Id, OwnerId, Kind, Name, Enabled, Priority, PublishedRevisionId, CreatedAt, UpdatedAt |
| `WorkflowDrafts` | WorkflowId (key), Definition, UpdatedAt |
| `WorkflowRevisions` | Id, WorkflowId, Number, Definition (including `options`), PublishedAt |
| `WorkflowTriggers` | RevisionId, EventType |
| `WorkflowDependencies` | RevisionId, ResourceType, ResourceId (connections, folders, tags, fields, workflows) |
| `WorkflowRuns` | Id, WorkflowId, RevisionId (or TestDefinition for tests), OwnerId, EventId, SubjectFileId, State, Outcome, RetryNumber, CancelRequestedAt, TriggerData, Origin (depth, ancestry), Test, CreatedAt, StartedAt, CompletedAt, ExecutionExpiresAt, DataExpiresAt, ErrorCode |
| `WorkflowStepRuns` (execution data) | RunId, StepId, NodeType, NodeVersion, PluginId, PluginRelease, ConnectionRevisions, State, Port, Attempts, ExternalStartedAt, ResumeAt, Outputs, ErrorCode, FileRevisions, StartedAt, CompletedAt |
| `WorkflowOperations` (execution data) | Key (unique), RunId, Result, CreatedAt |
| `WorkflowRunHistory`, `WorkflowStepHistory` | Redacted projections of the above for display: states, timing, versions, and outputs, settings, errors and logs as the history mode allows |
| `WorkingItems` | Id, RunId, StepId, Kind (`content`, `working-attachment` or `test-preview`), Path, Name, MimeType, Size, Sha256, Width, Height, CreatedAt, ExpiresAt |
| `IntakeReservations` | FileId (key), RunId, OwnerId, State, CommittedByStepId, ReservedBytes, QuarantinePath, QuarantinedAt, ExpiresAt |
| `FileLocks` | FileId (key), HolderJobId, LeaseToken, ExpiresAt |
| `Connections` | Id, OwnerId (null when shared), Type, Name, Settings, Protected, Features, Revision, Limits, AllowPrivateNetwork, CreatedAt, UpdatedAt |
| `ConnectionGrants` | ConnectionId, UserId or WorkflowId |
| `FieldDefinitions` | Id, OwnerId, Key, Label, Type, Options, ShowOnShares, PluginId, CreatedAt |
| `FileFields` | FileId, FieldId, typed value columns, Provenance, UpdatedAt |
| `Attachments` | Id, FileId, Name (unique per file), Kind, BlobId, Size, Provenance, CreatedAt |

Reserved files are `StoredFile` rows in a new `FileState.Pending`, skipped by the library, search, folder counts, bulk actions and backups. Their lifecycle is in `IntakeReservations`.

API: `/api/v1/workflows` (list, create, get, draft get and save, validate, publish, enable, disable, reorder, duplicate, delete, export, import, test, run on files), `/api/v1/workflow-runs` (get, retry, rerun, cancel, confirm, delete history, release and delete quarantine), `/api/v1/workflow-nodes` and `/api/v1/connection-types` (descriptors), `/api/v1/connections` (with test and dependents), `/api/v1/fields`, `/api/v1/files/{id}/fields`, `/api/v1/files/{id}/attachments`. Validation and publish return the structured issues described in [Validation](#validation).

## Editor

The editor ships with the engine as a basic Vue Flow canvas (MIT; Nuxt UI has no graph canvas). Everything around the canvas (panels, forms, menus, dialogs, toasts) uses Nuxt UI components, semantic theme tokens and strings from `en.json`, consistent with the rest of the app.

- **Canvas:** nodes, ports and edges, auto-layout, zoom and fit, delete and duplicate. A keyboard-accessible outline of the same graph serves screen readers and small screens.
- **Node picker grouped by function,** using each descriptor's category: Triggers, Logic, Organize, Content, Data, Share and notify, AI and text, Flow. The plugin that provides a node is shown as secondary text, not as the grouping. Search covers names and descriptions.
- **Suggested inputs on insert.** When a node is added after a step, its required inputs are pre-filled with the nearest compatible ancestor value (a content input gets the closest upstream `content`, a target gets `subject`). Suggestions are marked as such in the panel and are ordinary references the user can change or clear; nothing is hidden or locked.
- **Settings panel** generated from the schema: required settings first, then optional ones, then an **Advanced** section, collapsed by default, for execution settings (retries, timeout, `onError`, target override, field write mode, attachment conflicts).
- **Value picker** for every bindable input, with three modes:
  - *Literal:* the schema's widget (text, number, switch, enum, folder, tag, field or connection picker).
  - *Reference:* a tree of the values available at that step, limited to ancestors and filtered to compatible types. Conditional ancestors are marked "may be missing".
  - *Template:* string inputs only; text with placeholders from the same tree, and a live preview against the last test run.
- **Validation from the backend.** The editor validates the draft through the API and uses each issue's `stepId` and `path` to outline the node and the exact field, with the message beside it. Errors and warnings look different, and a summary lists them all with links to each.
- **Draft status** with Publish and Discard, and **Test** with per-step results, previews, and the two external switches.
- Node names and descriptions come from descriptors; built-in nodes also have `en.json` keys, which win when present.

## Delivery

Work proceeds in this order. Each step builds on the previous ones and on the same contracts; later steps add nodes and features, not new engines.

1. **Node contracts and graph validation.** Descriptors and executors in `Avenvail.Plugins`, settings schema generation, plugin release versions, definition parsing, dependency and reference rules, value types, structured validation issues.
2. **Durable sequential execution.** Runs and step runs, one step job per run, dispatch from events and manual runs, value resolution with missing and null semantics, templates, Wait continuations, states, limits and fair scheduling.
3. **Conditions, branching and joins.** Condition and switch, edge activation, skip propagation, joins, deterministic ordering.
4. **Recovery, fencing and operation idempotency.** Fenced transactions for every mutation, operation records, file locks, cancellation, uncertain external outcomes, retrying failed runs, loop ancestry.
5. **Drafts, publishing and run history.** Drafts and revisions, execution data versus history, history modes and redaction, retention.
6. **Basic visual editor.** The canvas, node picker, settings panel, value picker and backend validation display.
7. **Isolated test workspace.** Draft snapshots, the overlay, external switches, test previews.
8. **Intake processing and quarantine.** Upload profile assignment (fail closed), reservations and their lifecycle, working content, Load content and Save file, primary save rules, quarantine and recovery, staging limits and storage accounting, image content nodes.
9. **Fields, attachments, connections, OCR and AI.** Fields with write modes, attachments with conflicts, working attachments, search, provenance, share privacy, connections with capabilities and features, HTTP, Discord, OCR sidecar and AI nodes.

Library nodes available from step 2 on: manual and file triggers, set values, rename, tags, move, share, trash, wait, stop. **Proof after step 5:** a manual library workflow that renames and tags images wider than 1920 px and moves other files to a folder passes every engine test below. **Proof after step 8:** the ShareX example at the top of this document, including crash and quarantine recovery. **Proof after step 9:** OCR and AI classification sort screenshots into folders by topic, with their text searchable, against a local model.

**Later, on the same contracts:** external worker execution (tier 2, serving the same descriptors), human review steps, file versions with Replace content, and the community plugin index. No distributed workers, extra infrastructure or scripting runtime.

**Docs:** the Automations guide in the docs site (`docs-site/content/04.automations`), this document kept in step with what's built, and the plugin development page (`docs-site/content/13.development/2.plugins.md`) extended with "Writing a node" and "Writing a connection type".

## Required tests

Automated tests, mostly integration tests against SQLite with the job runner driven step by step (as in `ProcessingTests`), cover:

| Area | Cases |
| --- | --- |
| Dispatch | Duplicate event dispatch starts one run; repeated `workflow.dispatch` jobs are no-ops; at most one step job per run is ever queued. |
| Crashes and leases | Crash between an external call and recording its result (keyed retries; unsafe stops in `needs_confirmation`); lease expiry mid-step with a second worker taking over and the first unable to commit any mutation, not only its result. |
| Storage commits | Fence rejection and crash after an object write leave no visible file and the reconciler removes the object. |
| Internal effects | Repeated Save file, Create share link and folder creation produce one effect each, including across a run retry. |
| Graph | Branch activation and skip propagation; joins of two and three branches; JSON order has no effect; missing upstream outputs (required fails, optional defaults); rejected references to unrelated branches; structured issue codes and paths. |
| Values | Missing vs `null` vs `""` vs `false` vs `0` in conditions, templates and required and nullable inputs. |
| Revisions | Publishing while runs are in progress; tests use their snapshot after the draft changes; a removed node major version fails as `node_version_unavailable` without upgrading. |
| Retry | Retrying a failed run preserves succeeded steps, re-settles edges, reuses operations, and refuses when working items expired; only `failed` runs can be retried. |
| Cancellation | Before a step, during a step (cooperative and ignored token), racing a committing mutation; committed effects preserved and listed. |
| Connections | Deletion blocked by dependents; modification mid-run records the revision used; missing features rejected; usage limits reschedule; unauthorized references rejected at publish and execution. |
| Concurrency | Two workflows and a user changing the same file at once; executing, queued and waiting counted separately; library jobs keep their share under sustained intake. |
| Intake | Fail closed for disabled, deleted, invalid and filter-rejected assignments; cancellation before and after the primary save (never `save-received`); same primary Save retried vs a different primary Save; reservation transitions and concurrent retry and release; stable links through every outcome; profile wait and bypass. |
| Staging and quota | Working-item retention and cleanup on success, cancel, failure, expiry and retry; global and per-user staging limits; quarantine cap fallback; reservation accounting. |
| Access | Quarantine and working items private to the owner and to their run; unauthorized file, folder, tag, field and attachment references. |
| Outbound | Private, loopback, link-local and metadata addresses refused, including after redirects and DNS changes; downgrade refused; credentials stripped on cross-origin redirects; allowlist exceptions. |
| Testing | Overlay isolation, downstream steps see simulated state, nothing committed, no events; external processing and external mutation switches work independently; previews expire. |
| History | `minimal`, `failures`, truncation and history deletion don't affect retries or recovery; redaction of secrets, credential URLs and headers; retention pruning of each category. |
| Wait | Restart during a Wait resumes on time without holding a worker and without a second job for the step. |
| Loops | Direct (A → A) and indirect (A → B → A) loops stopped by ancestry; depth cap. |
| Data | Field write modes including `keep-user-values`; attachment conflicts; fields and attachments absent from share pages. |

## Implementation notes

What the implementation settled, and where it differs from the text above:

- **Built:** definition parsing and validation with structured issues; settings schemas from settings records; the published JSON Schema (`docs/schemas/workflow-v1.json`); runs, step runs, one `workflow.step` job per run with atomic handover; dispatch for `file.uploaded` and `file.tagged` (only for owners with an enabled listener); manual runs; references, templates and missing/null semantics; condition, switch, joins and skip propagation; Wait continuations; fenced mutation and bookkeeping transactions; operation records; file locks; cancellation; retrying failed runs; loop ancestry and depth; concurrency limits per workflow and per user; resource classes (in process); drafts, revisions and publishing; history projection with modes and redaction of sensitive outputs; retention. Core nodes: condition, switch, set values, rename, add and remove tags, move to folder, create share link, move to trash, wait, stop. Triggers: manual, file uploaded, tag added.
- **Editor (step 6):** the Automations page, the workflow page with a Vue Flow canvas (with a right-click menu to add, duplicate and delete steps and remove connections), an outline view, the node picker, schema-driven settings with the value picker, backend validation on nodes and fields, publish, discard, enable, the Runs tab and the run page. Manual workflows run from Files: right-click a file or a selection, or open More actions, and choose Send to workflow. Event-triggered library workflows accept sent files too (each trigger builds its event's payload from the file, `PayloadForFileAsync`), and intake workflows take them as new uploads: `IntakeService.SendAsync` reserves a file with `ReplacesFileId` and `onFailure: discard`, and the primary save moves the original's live shares to the new file and trashes the original. Missing required settings show as "Not configured" and stay unmarked on fields until the field is touched or a test or publish is attempted; other errors always show. The Problems panel under the canvas lists every issue and jumps to its step and field. Publish and Test are refused in the editor while errors remain. Workflow settings hold the name, the Active switch (which runs the published version) and the run options.
- **Test workspace (step 7):** `POST /workflows/{id}/test` validates the draft and stores it as a test revision (`Test`, number 0, not counted among published revisions), then starts a test run of it on the chosen file (and tag, for Tag added). Changes go to `WorkflowTestFiles`, an overlay of the run's file values, and later steps read through it. Tags and folders a test would create get virtual ids derived from the run and name; a test share link is a placeholder URL; a test trash hides the file from later steps. No library rows or events are written, so no other workflow starts. The overlay is deleted when the run finishes, and prune removes leftovers and test revisions without runs. Test runs aren't retryable, don't count as a workflow's last run or failures, and keep history as long as succeeded runs. A test whose trigger would skip the file is refused (`test_filtered`) and its snapshot deleted. The editor shows each step's state on the canvas and outline, and the selected step's result in the panel.
- **Intake (step 8):** an upload with an intake workflow is staged under `temp/workflows`, inspected (type from its bytes, SHA-256, and size and date taken from plugins' `IContentInspector`s), and reserved in one transaction: a `Pending` `StoredFile` with no blob yet, its share link, the run, the received working item and an `IntakeReservations` row. Every reservation transition is a conditional update. Pending files are excluded from listings, search and counts; their raw and thumbnail links wait up to `Avenvail:Workflows:PendingServeWait` (20 s) and then answer `503 file_processing` with `Retry-After`, and the share page shows a processing page that refreshes. `GET /api/v1/uploads/{id}/state` lets clients (and the web upload queue) follow a pending upload. When an intake run ends (or any run with working items), a `workflow.finalize` job applies `onFailure` and deletes working items, keeping them for failed runs that can still be retried. Quarantined content moves to `quarantine/` under the data directory. Quarantine has its own endpoints: `GET /api/v1/quarantine`, `GET /quarantine/{fileId}/content` (always an attachment), `POST /quarantine/{fileId}/release` and `DELETE /quarantine/{fileId}`. Retrying a quarantined run moves the reservation back to `pending` (`409 reservation_changed` if it is no longer quarantined, `retry_data_expired` if the received content is gone). Prune expires quarantine after `QuarantineRetention` (30 days) and cancels intake runs still going then.
- **Fields and attachments (step 9, part 1):** `FieldDefinitions`, `FileFields` (typed index columns `FilterText`, `NumberValue`, `DateValue` for filtering) and `Attachments` (blob-backed, unique name per file ignoring case). `/api/v1/fields`, `/api/v1/files/{id}/fields/{fieldId}` and `/api/v1/files/{id}/attachments`. A type or choice change converts values and refuses with `field_values_incompatible {count}` unless `dropIncompatible` is set. Provenance is `user`, `api` (token id) or `workflow` (workflow, revision, run, step, node). Write modes are `keep-user-values` (default, workflow option `fieldWrites`), `overwrite`, `if-empty`, `append` (lists) and `fail-if-set`; writing the current value is a no-op and emits no event. Nodes: Set field, Add attachment, Save file `fields` and `attachments`, and the Field changed trigger (`file.field-changed`). `TextInput` settings take a literal, template, or an attachment or working attachment reference, read through `IWorkflowContent.ReadTextAsync`. Test runs keep fields in the overlay and stage attachments as working attachments. Attachments are served as `text/plain` with a sandbox CSP, and never on share pages.
- **Search:** see ADR 0013 and 0021. Names, tags, searchable fields and text and Markdown attachments each get an entry in `SearchEntries`, with their text in the FTS5 table `SearchPassages` (unicode61, diacritics removed; long attachment text is split into passages), written in the same transaction as the change. Set field writes from real runs are indexed; test runs never are. `q` keeps substring name matching; every word must match somewhere on the file (each quoted, so FTS syntax can't be injected). Results are distinct, keep scope, filters, sort and cursors, and explain up to 3 matched sources per file. `search.reconcile` runs every 6 hours, restore rebuilds the index, and `admin rebuild-search` rebuilds it by hand.
- **Upload profiles:** until profiles are their own objects, each API token carries the profile settings itself (`PUT /api/v1/tokens/{id}/intake` with `mode` `automatic`, `workflow` or `bypass`, `workflowId` and `waitSeconds` 0 to 60, under Settings › API tokens › Intake). The web app always uses `automatic` with no wait. File received has `mimeTypes`, `maxSizeMb` and `tokens`; `tokens` only narrows automatic selection, so an explicit assignment always applies and fails closed on the other filters.
- **Save file:** settings are `content`, `primary`, `name`, `folder`, `createPath` (a separate setting, not nested in `folder`), `tags` (ids), `tagNames` (created when missing), `share`, `shareExpiresIn` and `keepExtension`. The inspector shows `primary` as *The upload* or *An additional file* (only the latter in library workflows), one editor for `tags` and `tagNames`, and Destination, Tags, Fields, Attachments and Sharing sections. A primary Save keeps the upload's folder and reserved share link unless it sets others. `originalFolder` uses the folder of the run's file (`IWorkflowFiles.GetFolderAsync`); the folder picker offers it as an option (`x-editor: folder` with `x-editor-with`), in Move to folder too. `replace` (library workflows only, `replace_not_allowed`) keeps the file's row, links, tags, fields and attachments: `KeepPreviousAsync` adds a trashed `StoredFile` holding the old blob, processor output is dropped and made again, and the file gets `file.updated` rather than `file.uploaded`, so workflows for new uploads don't run on it again. Load content copies a library file into a working item, which counts toward the run's baseline.
- **Validation:** `primary_save_missing`, `primary_save_conflict` (two primary Saves that aren't on exclusive branches of one condition or switch), `primary_not_allowed` (library workflows), `target_pending` (a step that changes the subject, or reads it, before every path has passed a primary Save), `content_not_bound` (a literal content value) and `node_kind_not_allowed`. The warning `content_superseded` flags a step that reads content which content steps before it changed, directly or through a chain of them; it names the last change that always runs first (`WorkflowValidator.MayNotHaveRun`, as for `reference_conditional`) and fits the setting (`WorkflowValidator.Accepts`, as for `reference_format_mismatch`). The editor avoids it by pointing the next step at a newly inserted content step's output. Other soft checks live in `WorkflowWarnings` too: `content_unused` and `result_unused` (steps without an effect, per `NodeDescriptor.HasEffect`, whose values no later reachable step references, and which are a dead end or have one port and no error edges); `save_unchanged_copy` (a non-primary Save file of a Load content output, or of `trigger.content` when another Save file of it can also succeed in the run, judged with both steps' error edges left out); `branches_empty`; and `wait_at_end`.
- **Image nodes:** `avenvail.images` adds strip metadata, auto-crop (trims a border matching the top-left pixel within a tolerance), resize, convert (PNG, JPEG, WebP) and compress (keeps the input when re-encoding doesn't make it smaller). They decode PNG, JPEG, WebP and GIF (first frame, saved as PNG), apply the EXIF orientation, and never write metadata. Each output is a new working file named after its input with the new extension.
- **Limits:** `Avenvail:Workflows` has `MaxWorkingFiles` (10), `MaxWorkingBytesFactor` (4), `MinWorkingBaselineBytes` (64 MiB), `MaxStagingBytes` (10 GiB), `MaxStagingBytesPerUser` (2 GiB, including open resumable uploads), `MaxQuarantineBytesPerUser` (1 GiB), `MinFreeDiskPercent` (5) and `IntakeExecutionLifetime` (1 hour). Uploads that don't fit answer `507 storage_full`, or `507 quarantine_full` when the policy is `quarantine` and the owner's quarantine is full. There are no user quotas yet, so a reservation counts only toward staging.
- **Fair scheduling:** intake step jobs have priority 1 and are claimed first, except that every fourth claim (`LibraryClaimShare`, 0.25) prefers library jobs, so library runs keep a share under sustained intake.
- **Intake tests:** testing an intake draft uses a library file as the received content. The primary Save writes to the test overlay; no reservation is made.
- **Backups** don't include working files or quarantine (see the self-hosting backup guide).
- **Not yet:** File ready (needs `file.processed`) and moved-into-folder triggers; `BeginExternal` and `needs_confirmation` (no unsafe node exists yet); Re-run; template preview; the two external switches and test previews (an external step fails a test with `test_external_unavailable`); upload profiles as their own objects.
- **Step shapes:** a step's ports and outputs can depend on its settings (switch cases, set values names), so the workflow, draft and validate responses carry `steps: [{ stepId, ports, outputs }]` from each descriptor's `PortsFor` and `OutputsFor`. The editor uses them for handles and the value tree; `/workflow-nodes` keeps the static shape for new steps.
- **Layout:** positions aren't part of definitions or revisions. The draft keeps an editor-only `layout` (step positions, at most 64 KB) saved with `PUT /draft` and returned by `GET /workflows/{id}`; changing it doesn't count as an unpublished change. Steps without a saved position are laid out left to right by longest path from the trigger, and Tidy up re-applies that layout. Each browser remembers the canvas viewport per workflow.
- **Node picker:** one registry, search and compatibility module (`frontend/app/utils/nodePicker.ts`, `useNodePicker`) serves two views: the step browser (a modal with categories, grouped results and Recently used) and the quick picker anchored to a **+**, which leads with steps that take a value the source step produces. Unavailability mirrors the validator's `node_kind_not_allowed` and `node_admin_only`, so a step the server would reject can't be chosen; a step whose connection isn't set up yet can. Recently used steps are kept per user in `UserPreferences` (`GET` and `POST /api/v1/workflow-nodes/recent`, the eight most recent node ids). Descriptors may declare `Aliases` and `Keywords` for search.
- **Workflow templates (step 9, part 3c):** a template is a portable document (`format: "avenvail.workflow-template"`, `version: 1`) holding a definition whose connection, folder, tag and field settings are `{ "resource": "key" }` placeholders, a `resources` list (key, type, name; fields add key, type and options), and an optional layout. `WorkflowTemplate` parses and checks it against the node registry (placeholders declared and type-matched, no literal ids, missing node types listed). Plugins register templates with `AddWorkflowTemplate(json)`; ids start with the plugin id and are checked at startup. `GET /api/v1/workflow-templates` lists them with what each connection resource needs; `POST /api/v1/workflow-templates/inspect` checks an uploaded one; `POST /api/v1/workflows/import` (`templateId` or `template`, `resources` mapping each key to `{ id }`, `{ create: true }` or null) creates an unpublished draft, creating or reusing folders (top level, by name), tags (by name) and fields (by key) only when asked; `GET /api/v1/workflows/{id}/template` exports the draft, naming resources after their current names and dropping literal file refs. Official templates live in `workflow-library/<slug>/template.json` at the repository root; `WorkflowLibrary` embeds them in the server and registers each under the plugin its id starts with, skipping those whose plugin is turned off or not installed. Later: sharing a template by link. An instance could serve a template document at an unguessable public URL (like a share link); opening that link on another instance (or pasting it under Import) fetches the document through the outbound HTTP rules and continues with the same inspect and import path. The document already carries no instance ids, so nothing else changes.
- **Template editor:** template settings use one shared editor (`components/automations/template/TemplateInput.vue`) built on Nuxt UI's `UEditor` (Tiptap), with a `mergeField` inline atom node (`app/editor/mergeField.ts`) whose only attribute is the placeholder's exact text. The editor document is never stored: `utils/template.ts` turns the template string into paragraphs of text and merge fields and back, and opening a template without editing it leaves the stored string untouched. Unknown paths and filters stay as tokens marked invalid. `{{` opens `UEditorSuggestionMenu` with a `mergeField` handler; typing `}}` and pasting text convert whole placeholders to tokens. Key presses inside the editor and its popovers don't reach the canvas shortcuts.
- **Text formats:** `TextFormat` on a setting adds `x-format` (`plain`, `markdown`, `json`) and, with `Connection` and `Feature`, `x-format-when: { connection, feature }` to its schema; this is presentation only and independent of the binding mode. The catalog check rejects an unknown format or a `connection` that isn't a sibling connection setting. `SettingField` derives the editor's format from them and falls back to plain, with a notice, when the chosen connection lacks the feature; it never strips formatting. Markdown goes through `app/editor/markdown.ts`: placeholders are swapped for keys before parsing with Tiptap's `MarkdownManager` and come back as merge fields carrying their marks (and as link hrefs), and a custom serializer writes the document back. `markdownFit` compares the round trip with the stored text: `exact` opens visually, `rewrites` opens as source with an "Edit visually" opt-in, and `unsupported` (tables, HTML and other tokens outside an allowlist) stays as source. `TemplateField.vue` wraps the inline editor with the source toggle and the expanded editor (`ExpandedTemplateEditor.vue`), which edits a draft and writes it only on Apply. Link addresses must pass `safeHref` (http, https, mailto or a placeholder).
- **Connections UI:** adding a connection is two steps, a service catalog built from `ConnectionTypeDescriptor` and `ConnectionPreset` presentation metadata (category, logo, setup link, keywords, per-preset `Advanced`, `Primary` and `Required` settings), then a schema-driven form for that service. Testing is separate from saving: `POST /api/v1/connections/draft/test` and `/draft/models` work on unsaved settings and store nothing. `components/ai/ModelPicker.vue` is the one model picker, for connection forms and AI step settings. Connections may set `TimeoutSeconds` below their type's `Timeout`. Each connection has a page (`/automations/connections/{id}`) with its configuration, models, usage and dependent workflows.
- **Inspector presentation:** descriptors may add optional, declarative hints that change only how settings are shown: `[Group]` with `NodeDescriptor.Groups` (`SettingGroup` with id, label, collapsible, help and empty summary), `[VisibleWhen]`, `Setting.Placeholder` and `[PlaceholderWhen]`, `Setting.Unit` (a duration picker's starting unit), `[Choice]` (with an optional workflow kind), `[Editor]` (with `With` for settings an editor also edits) and `NodeOutput.Label` and `Description`. The schema carries them as `x-group`, `x-visible-when`, `x-placeholder`, `x-placeholder-when`, `x-unit`, `x-choices`, `x-editor` and `x-editor-with`; `/workflow-nodes` adds `groups`. The registry refuses hints that name an undeclared group or setting. Nodes without hints get the default layout: inputs, other settings, Outputs, Advanced. Hidden or collapsed settings keep their values. Bound values keep their serialized form (`{ "ref" }`, `{ "template" }`); the template editor shows placeholders as tokens and has a raw expression mode.
- **Value formats:** `NodeOutput.Format` (one of `ValueFormats`: `text`, `transcript-segments`, `image`, `audio`, `video`, `document`; null when it depends on the run) says what a content or attachment output holds, and `[Accepts]` (schema `x-accepts`) lists what a setting reads. The validator reports `reference_format_mismatch` (error) when both are declared and differ, and `reference_format_structured` (warning) when a text setting without `Accepts` reads a structured format. The value picker and step suggestions leave mismatched outputs out; outputs without a format always fit.
- **Configuration surfaces:** `NodeDescriptor.Surface` (`inline`, `expanded`, `both`) is listed by `/workflow-nodes` as `surface`. `NodeGuide` was removed in favour of a one-sentence `Description`, group help and output descriptions. Inline steps are edited in the inspector. For `expanded` steps (AI nodes, Save file, Condition, Switch, Send webhook, and the media steps that make a new file: Compress video, Convert video, Extract audio, Extract video frame, Make GIF) the inspector shows read-only section summaries with **Configure step** and per-section **Edit**, and the larger editor (`StepEditor`, 1040 px wide, as tall as its content between 24rem and 760 px with the tab panel scrolling, max 95vw×90dvh, full screen on phones) has real tab panels: Configuration, Advanced (groups with `SettingGroup.Advanced`, then onError and the step id), Outputs and Test. `both` keeps the inline form and adds Configure step. Both surfaces call `useStepForm` against the same step object, so there is one draft, one save path and the usual undo. Presentation-only metadata: `SettingGroup.Advanced`, `Setting.Span` (`x-span: half`, paired in declaration order inside a section; one 34rem container query decides two columns (24 px column gap) in the inspector and the larger editor alike, and paired settings share a CSS subgrid so their inputs line up; half-width long text, lists and objects are refused at registration), `AddOptional` (optional empty settings behind Add buttons), `[Summary]` (`x-summary`, the canvas summary) and `NodeOutput.MayBeEmpty`/`Example`. AI nodes use the groups model, inputs (add-optional, phrased as a question), their task group, and advanced instructions and generation groups. `ai-categories` and `ai-values` are tables; category ids and value keys are made from the name while a row is new and kept on rename, and `AiExtractField.Label` (optional) holds the value's display name. Before test and publish the editor adds client-side model issues from the cached model catalogs (`useAiModelIssues`): a feature the effective model is known not to support (images when an image is set, structured output or JSON mode when required) is an error, an unknown one is a warning, and no model at all is an error. Clicking an issue of an expanded step opens the editor on the tab and field. Single-step tests aren't built yet; the Test tab shows the step's result from the latest workflow test run. The other AI nodes follow the same layout: Describe image asks *What kind of description do you want?*, Suggest tags *Which tags may the AI suggest?*, Summarize *How detailed should the summary be?*, Generate text *What do you want the AI to write?* and Detect *What do you want the AI to look for?*
- **AI text, detect and tag nodes:** describe image, summarize and generate text call `AiSession.CompleteTextAsync` (free text, `outputMode: "text"`, no schema, so the settings record hides `RequireStructuredOutput` behind an explicit interface implementation). Detect has ports `yes`, `no` and `unsure`: a decision model's predicate probability p gives the likelier answer with confidence max(p, 1-p), and confidence below `minConfidence` goes to `unsure`; a language model may answer `unsure` itself. `NodeDescriptor.PlaceholderPort` picks the port a test run's placeholder result takes (detect: `unsure`). Suggest tags offers tags from `IWorkflowFiles.ListTagsAsync` (most used first, up to 500, or the chosen ones): a language model picks names, matched case-insensitively, and may suggest new ones only when none fit; a decision model asks one predicate per chosen tag (at most 50). It never creates tags: its `tags` output (`[{ id }]`) binds to Add tags' now-bindable `tags`, and `newTags` to `names`.
- **Hosted OCR:** `Avenvail.Plugins.Ocr` also registers Google Cloud Vision, Azure Document Intelligence, Amazon Textract (SigV4 signed by hand), Mistral OCR and LlamaParse connection types for `ocr@1`. They have neither the `languages` nor the `preprocessing` feature, so Extract text asks for `languages` only when a step sets a language. `IOcrClient.MediaTypes` lets Extract text refuse formats an engine can't read before sending. Azure and LlamaParse poll a background job within the step's remaining time. The AI connection types provide `ocr@1` through `AiVisionOcrClient`, which transcribes with the connection's default model.
- **Document text:** `Avenvail.Plugins.Documents` reads text a document already contains (PdfPig for PDF text layers; hand-rolled readers for OOXML, OpenDocument, EPUB, RTF and HTML via MimeKit's tokenizer; MimeKit for `.eml`), with caps on input size, unpacked zip bytes (`Budget`), PDF pages, decoded text bytes and output bytes (each cap sets `Truncated`), and DTDs refused. Every parsing loop checks the job's token through `TextBuilder.Tick`/`Budget`; PdfPig and MimeKit calls are checked between pages or parts only. Slides follow `presentation.xml` and notes the slide's own relationship; sheets follow `workbook.xml`, with file numbers as the fallback. A PDF whose pages all fail is an error, partial failures go to `UnreadPages`. Upload detection also recognizes UTF-16 (with a BOM) and Latin-1 text as `text/plain; charset=…`, which stays off the inline allowlist. Its file processor returns `ProcessorResult.Text`, which `FileProcessorJob` stores as a `text` attachment with `Source = processor` and provenance `{ "processor": id }`, replacing only its own earlier attachment and leaving a same-named attachment from anywhere else alone. The `avenvail.documents.read-text` step uses the same reader and returns a working attachment.
- **Save email attachments:** `SaveAttachmentsNode` in `Avenvail.Plugins.Documents` walks the message with `EmailReader.Open`, whose order depends only on the message, and keys each save by the attachment's position in it. One failed attachment doesn't stop the rest; the step then fails with `attachments_not_saved`, and `StepInterruptedException` (a lost lease, a canceled run) always stops it. A retry decodes and stages every attachment again before it finds what is already saved, which keeps `IWorkflowFiles` small at the cost of some reading and writing. `EmailMaxMessageBytes` limits email from a mailbox, not `.eml` files already in the library. `SaveFileRequest.Email` makes the save record a `FileEmails` row (sender, subject, date, Message-ID, and the message's SHA-256) in the same transaction as the file. The saved original isn't stored as an id: it's the owner's file with that hash, so it's found whichever is saved first. The row is copied when a file's content is replaced and is deleted with the file. Steps read it as the file value's `email` (`SourceEmail`), so history shows it like any other value: not at all with `minimal`. Test runs fill it in the same way. No file or share endpoint returns it yet.
- **Navigation:** Automations is a sidebar group with three routes: `/automations` (Workflows, also selected for `/automations/{id}` and `/automations/runs/{id}`), `/automations/connections` (and `/connections/{id}`) and `/automations/quarantine`, whose sidebar entry shows the quarantine count. The old `?tab=connections` and `?tab=quarantine` links redirect. The editor's own tabs are Editor, Runs and Settings (`?tab=runs`, `?tab=settings`, and `?runs=failed` filters the run list). The inspector opens on selection and closes on an empty selection unless pinned (`avenvail:workflow-panel-pinned`); the selected step and view are kept per workflow in session storage, the viewport in local storage as before. Hosting labels on connections come from the endpoint's host (loopback, private ranges and `.lan`-style names), falling back to the preset's hosting only when there's no address.
- **Values of any type** are `JsonElement` settings: `Undefined` is missing, `JsonValueKind.Null` is `null`. Settings of type `any` are always nullable.
- **Triggers** are part of the server (they need event and dispatch details), registered under the `avenvail.core` plugin id. All other core nodes are in `backend/plugins/Avenvail.Plugins.Core`.
- **Operation keys** carry the call's sequence within the step, `{runId}:{stepId}:{n}:{operation}`, so a step can make several changes of one kind. Executors must make their calls in a deterministic order. A step that saves a list of files names each save with `SaveFileRequest.Key` instead (`{runId}:{stepId}:item-{key}:save`), so a retry matches the same item even when others failed or were skipped.
- **References to a step with `onError: continue` or `route`** count as conditional: its normal outputs are missing after a failure, and its `error` value only exists on the error branch.
- **Setting patterns:** `RegularExpression` on a setting is enforced (switch ports and value names use it).
- **Job runner:** handlers that record their own outcome (the step job) mark it on a scoped `JobLease`, and outbox subscriptions can carry an envelope with the event id and a filter that skips events nobody listens for.

## Decisions

Settled 2026-11-30:

1. Branching (a DAG with joins) from schema version 1, replacing the original plan of linear workflows at first.
2. Every user can create workflows for their own files; administrator-only nodes; finer permissions later.
3. File ready is the default library trigger, and reports processing outcome.
4. Vue Flow for the canvas, which ships with the engine instead of a list editor.
5. Workflow-caused events may start other workflows, bounded by ancestry and depth 3.
6. Intake workflows with working content and Save file; failed intake goes to private quarantine by default, saving unprocessed content requires an explicit `save-received`, and cancellation never saves it.
7. Uploads respond at once with stable reserved links; upload profiles may set a bounded wait; explicit intake assignment fails closed.
8. Fields, attachments and connections as described, private on shares by default and with provenance.
9. All three architecture reviews' corrections and the delivery order above, as reflected throughout this document.
10. **Versioned sharing** will support both floating links (always the current version) and version-pinned links. Details wait for file versioning; until then only Save file with `replace` changes a file's content, and its links serve the new content.
11. **Private networks** are off by default; administrators open them per host or per approved shared connection.
12. **Names:** "Automations" in navigation and pages; "workflow" for a single definition and in the API, schema and contracts.
13. **Experimental version 1.** The schema and plugin contracts are frozen as experimental v1. Further changes need a concrete reason from implementation or tests.
14. **Definition version 2.** New workflows inherit the owner's zone, then the server default, then UTC. Schedules can override it. Each run snapshots its zone. Calendar dates compare by day, local times use that zone and timestamps with an offset identify instants. Existing revisions and unchanged drafts retain version 1. The first definition edit or an import upgrades the draft and pins old UTC defaults. See [Date rules](../docs-site/content/04.automations/03.editor.md#date-rules).
