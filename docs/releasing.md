# Releasing

Pushing a tag `vX.Y.Z` that points at a commit on `main` runs the Image workflow, which:

1. Builds the app image and the OCR worker image for `linux/amd64` and `linux/arm64` with the version baked in (reported by `/api/v1/instance`).
2. Pushes and signs `X.Y.Z` only, for both images, with build provenance (`mode=max`) and an SBOM attached. Signing is keyless cosign with the workflow's GitHub OIDC identity.
3. Once both images are signed, a single promote job (one at a time across all tags) verifies both signatures and only then moves the mutable tags. It decides from the tags as they are when it runs (`scripts/release-tags.sh`): `X.Y` moves only for the highest stable patch of that minor version, and `latest` only for the highest stable version overall. So a backport such as `v0.8.2` after `v0.9.0`, or rerunning `v0.9.1` after `v0.9.2`, leaves `latest` and `0.9` alone, and its GitHub release isn't marked latest. Pushes to `main` move the `main` tag the same way, unless a newer commit has landed since.
4. Creates a GitHub Release with notes generated from the merged pull requests, preceded by `docs/release-notes/X.Y.Z.md` when that file exists.

If several tags are pushed at once, GitHub keeps only the newest waiting promote job and cancels the others. Re-run a cancelled run's failed jobs to promote it; the version checks make that safe.

Base images in `Dockerfile` and `workers/ocr/Dockerfile` are pinned by digest. Dependabot's weekly docker update moves the digests when the tags get patched images; merge those before a release.

A prerelease tag such as `v0.8.0-rc.1` pushes only `0.8.0-rc.1` and creates a prerelease. Pushes to `main` publish the commit SHA and then move `main`, never `latest`.

## Cutting a release

1. Check that CI is green on the `main` commit you are releasing.
2. For a new minor version, update `AVENVAIL_IMAGE` in `deployments/digitalocean/avenvail-droplet.sh` and the image tags in `docs-site/content/` (installation, updating, reverse proxy, DigitalOcean and documentation pages) to `X.Y`. Add `docs/release-notes/X.Y.Z.md` for anything that needs action when upgrading. Merge that first.
3. Tag and push:

   ```bash
   git checkout main && git pull
   git tag -a v0.8.0 -m "Avenvail 0.8.0"
   git push origin v0.8.0
   ```

4. When the workflow finishes, edit the release notes on GitHub: add anything that needs action when upgrading and the versions this release upgrades from.

## Building multi-arch locally

The frontend and .NET build stages run on the builder's own architecture and produce architecture-neutral output; only the final stage is per platform. Building arm64 on an amd64 machine needs QEMU for that stage's one `RUN`:

```bash
docker buildx build --platform linux/amd64,linux/arm64 --build-arg VERSION=0.8.0-local -t avenvail:local .
```
