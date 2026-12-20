# Releasing

Pushing a tag `vX.Y.Z` that points at a commit on `main` runs the Image workflow, which:

1. Builds the app image, the OCR worker image and the media worker image for `linux/amd64` and `linux/arm64` with the version baked in (reported by `/api/v1/instance`).
2. Pushes and signs `X.Y.Z` only, for every image, with build provenance (`mode=max`) and an SBOM attached. Signing is keyless cosign with the workflow's GitHub OIDC identity.
3. Once every image is signed, a single promote job (one at a time across all tags) verifies their signatures and only then moves the mutable tags. It decides from the tags as they are when it runs (`scripts/release-tags.sh`): `X.Y` moves only for the highest stable patch of that minor version, and `latest` only for the highest stable version overall. So a backport such as `v0.8.2` after `v0.9.0`, or rerunning `v0.9.1` after `v0.9.2`, leaves `latest` and `0.9` alone, and its GitHub release isn't marked latest. Pushes to `main` move the `main` tag the same way, unless a newer commit has landed since.
4. Creates a GitHub Release with notes generated from the merged pull requests, preceded by `docs/release-notes/X.Y.Z.md` when that file exists.
5. When the release moved `latest`, moves the `live` branch to the tag (the Sites workflow), so the docs, website and demo go out with it. See [Sites](#sites).

If several tags are pushed at once, GitHub keeps only the newest waiting promote job and cancels the others. Re-run a cancelled run's failed jobs to promote it; the version checks make that safe.

Base images in `Dockerfile`, `workers/ocr/Dockerfile` and `workers/media/Dockerfile` are pinned by digest. Dependabot's weekly docker update moves the digests when the tags get patched images; merge those before a release.

A prerelease tag such as `v0.8.0-rc.1` pushes only `0.8.0-rc.1` and creates a prerelease. Pushes to `main` publish the commit SHA and then move `main`, never `latest`.

## Cutting a release

1. Check that CI is green on the `main` commit you are releasing.
2. Add `docs/release-notes/X.Y.Z.md` for anything that needs action when upgrading, and merge it first, together with the docs and website changes for the release: they go live with the tag. Docs, the website and the DigitalOcean installer use `:latest`, so no image tags need bumping.
3. Tag and push:

   ```bash
   git checkout main && git pull
   git tag -a v0.8.0 -m "Avenvail 0.8.0"
   git push origin v0.8.0
   ```

4. When the workflow finishes, edit the release notes on GitHub: add anything that needs action when upgrading and the versions this release upgrades from.
5. Check that the **Publish sites** job moved `live`, and that docs.avenvail.dev shows the release's changes once Cloudflare finishes building.
6. A new image starts out private on GHCR, from its first push (often a `main` build). After its first release, in the organization's **Packages**, open it, then **Package settings › Change visibility › Public**, and check that `docker pull ghcr.io/avenvail/<image>:X.Y.Z` works signed out.

## Sites

docs.avenvail.dev, avenvail.dev and demo.avenvail.dev are Cloudflare Workers whose production branch is `live`, not `main`. Merging to `main` builds preview versions only; the sites change when `live` moves. The Sites workflow (`.github/workflows/sites.yml`) moves it:

- After a stable release that moved `latest`, the Image workflow runs it with the tag. Prereleases and backports leave `live` alone.
- To publish a docs or website fix between releases, run **Actions › Sites › Run workflow** with `main` (or a tag or commit on `main`). It only moves `live` forward; tick **rewind** to move it back to an older commit, such as the last release. It publishes everything merged up to that commit, so docs for features that haven't been released yet go out too.

The workflow refuses anything that isn't on `main`. It pushes with a deploy key, because the `GITHUB_TOKEN` can't push a ref whose new commits change files in `.github/workflows/`. If the key is missing, the Image workflow's **Publish sites** job fails; the release itself has already been published by then, so fix the key and run Sites by hand with the tag.

### One-time setup

1. Create the branch at the current `main` from a clone:

   ```bash
   git fetch origin
   git push origin origin/main:refs/heads/live
   ```

2. Make a deploy key: `ssh-keygen -t ed25519 -N "" -C "avenvail live branch" -f live_deploy_key`. In the repository's **Settings › Deploy keys › Add deploy key**, paste `live_deploy_key.pub`, title it `Sites workflow`, and tick **Allow write access**. In **Settings › Secrets and variables › Actions**, add a repository secret `LIVE_DEPLOY_KEY` with the contents of `live_deploy_key`. Then delete both files.
3. Optionally, protect the branch: **Settings › Rules › Rulesets › New branch ruleset**, name `Live`, enforcement **Active**, target branch `live`, rules **Restrict updates** and **Restrict deletions**, and under **Bypass list** add **Deploy keys** (and your own role). Only the workflow can then move it.
4. In Cloudflare, for each of `avenvail-docs`, `avenvail-website` and `avenvail-demo`: **Workers & Pages ›** the Worker **› Settings › Build › Branch control**, set the production branch to `live`, and keep preview builds turned on so pushes to `main` still build a preview. Save.

Cloudflare builds on the next push to `live`. A push of 20 or more commits ignores the build watch paths and builds all three Workers; a smaller one builds only the Workers whose watch paths it touches.

## Building multi-arch locally

The frontend and .NET build stages run on the builder's own architecture and produce architecture-neutral output; only the final stage is per platform. Building arm64 on an amd64 machine needs QEMU for that stage's one `RUN`:

```bash
docker buildx build --platform linux/amd64,linux/arm64 --build-arg VERSION=0.8.0-local -t avenvail:local .
```
