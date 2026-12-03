# ADR 0012: Automation workflows

- **Status:** Accepted for 0.3. Schema and plugin contracts are experimental version 1.
- **Date:** 2026-11-30

## Context

Workflows are the feature that sets Avenvail apart (PROJECT.md §10). The durable job queue (ADR 0009) and compiled-in plugins (ADR 0010) exist, so workflows build on them. Plugin authors will depend on the node contract and the values passed between steps, and intake processing touches the upload path, so these need to be settled before code is written. Three architecture reviews required corrections (28, 20, then 13) and set the delivery order; all are applied. The full design is in [docs/workflows.md](../workflows.md).

## Decision

- **Workflows are a trigger and a DAG of steps,** stored as canonical JSON. Users edit a draft; publishing validates it into an immutable revision, and runs use the revision they started with. Revisions are never upgraded silently.
- **Dependencies come from edges only.** A step runs when all incoming edges are settled and one was activated; otherwise it is skipped and the skip propagates. References may point only at ancestors. One step runs at a time per run, in an order fixed by topological depth and step id.
- **Values are literals, typed references or explicit templates,** with missing, `null`, empty, `false` and `0` kept distinct. Required inputs that are missing fail the step. Existing resources are referenced by stable id.
- **Nodes are a serializable descriptor plus an executor,** registered by plugins. Descriptors declare kind, effects, retry safety, resource class, settings schema, outputs and ports, and are the shape external workers will use later. Step runs record the node version and plugin release that ran.
- **One durable job per step, and one active step per run.** Only the next deterministically chosen ready step is queued. Wait reschedules the same logical step job with a due time, holding no worker. Runs and steps have explicit `retrying`, `waiting`, `needs_attention`, `canceling` and `completed_with_errors` states.
- **Every transaction a step makes is fenced** by job id, lease token, state and lease expiry. Mutation transactions also require no cancellation request; engine bookkeeping (results, next step, finalization, quarantine) does not, so cancellation never blocks its own finalization. Handing the per-run job key to the next step is one atomic transaction. Rescheduled jobs record a continuation reason, and only an explicit Wait completes without calling the executor. Storage writes go to a new key before a fenced metadata commit, and orphans are reconciled (ADR 0007).
- **Cancellation is persisted, immediate for queued, waiting and retrying runs, and cooperative for running steps.** Committed effects are kept and listed; canceling an intake run never saves the unprocessed original.
- **Execution data and history are separate.** Retries and recovery read only execution data; history modes, truncation and deletion affect only the user-facing projection. Only `failed` runs can be retried at first: succeeded steps and their operations are preserved, edges are re-settled from them, and the retry gets a fresh bounded deadline without extending quarantine. Re-run on a newer revision is library-only for now.
- **Internal mutations are operations with durable keys,** recorded in the same transaction, so Save file and Create share link take effect once. Retrying the same primary Save returns its original result; a different primary Save fails with `primary_already_saved`. External effects are keyed (deduplicated only if the receiver honors the key; generic webhooks are unsafe unless the connection says otherwise) or unsafe; an unsafe step with an uncertain outcome stops for the owner's confirmation. Nodes declare internal mutation, external processing, data transmitted, external mutation, cost and retry safety separately.
- **A run's subject is fixed at start.** File-changing nodes take an explicit target that defaults to it. Concurrent changes to one file go through a per-file lock and revision checks.
- **Intake workflows** run between upload and save. Explicitly assigned workflows fail closed. Uploads get stable reserved links at once (upload profiles may add a bounded wait). The reservation has its own lifecycle (`pending`, `active`, `quarantined`, `discarded`, `expired`) with atomic transitions. An intake run can't succeed without committing its primary reservation (`primary_not_saved`). A run that doesn't save the primary file sends the received content to private quarantine by default; saving unprocessed content must be chosen explicitly. Quarantine capacity is reserved at upload, and uploads are refused when it can't be. Pending uploads reserve quota; staging, quarantine, committed files and attachments are accounted separately.
- **Loops are stopped by ancestry and depth.** File ready fires once per processing generation.
- **Names and later work:** "Automations" in navigation, "workflow" in definitions and contracts. Private networks are off by default. Versioned sharing (floating and pinned links) waits for file versions.
- **Files gain fields and attachments,** private on shares by default and with recorded provenance, with explicit field write modes and attachment conflict handling. Large outputs travel as run-scoped working attachments, distinct from stored attachments.
- **Connections** are plugin-defined, used through capabilities with features (such as `ai.chat` with `image-input` and `structured-output`), with encrypted secrets, scoped access, usage limits, revisions and dependency tracking. Encryption with keys in the data directory protects against leaked database files, not a stolen data directory; keys can be protected from outside it. Credentials are redacted and never forwarded across origins on redirects.
- **Retention is split:** working files, failed-intake recovery, quarantine, execution lifetime and run history each have their own setting, and workflows choose how much history to keep.
- **Testing runs an immutable draft snapshot in a run-scoped workspace,** so simulated changes are visible to later test steps without touching real files. External processing and external mutations are enabled separately.
- **Validation returns structured issues** (severity, code, step id, setting path, message), which the editor uses to highlight nodes and fields.
- **Concurrency limits count executing, queued and waiting runs separately,** and library jobs keep a share of claims under sustained intake.
- **Delivery order:** node contracts and graph validation; durable sequential execution; branching and joins; recovery, fencing and idempotency; drafts, publishing and history; a basic Vue Flow canvas; the test workspace; intake and quarantine; then fields, attachments, connections, OCR and AI.

## Consequences

- More engine work up front (fencing, operations, file locks, test overlay, quarantine, split execution data and history) in exchange for correctness the node catalog can rely on.
- One active step per run means a run never runs two steps at once, even on independent branches.
- One job per step costs queue round trips for cheap steps. Batching can come later without contract changes.
- Delivery stays at least once. Unsafe external nodes can repeat after a crash; this is declared, not hidden.
- Quarantine lives on local disk and is not in backups.
- Plugins still run with full trust; review remains the control until external workers exist.
- Uploads gain a pending state, upload profiles gain intake settings, and the job queue gains priorities and resource-class limits (ADR 0009).
