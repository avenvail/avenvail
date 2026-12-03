# Releasing

Pushing a tag `vX.Y.Z` that points at a commit on `main` runs the Image workflow, which:

1. Builds the app image and the OCR worker image for `linux/amd64` and `linux/arm64` with the version baked in (reported by `/api/v1/instance`).
2. Pushes `X.Y.Z`, `X.Y` and `latest` to `ghcr.io/avenvail/avenvail` and `ghcr.io/avenvail/avenvail-ocr`.
3. Creates a GitHub Release with notes generated from the merged pull requests, preceded by `docs/release-notes/X.Y.Z.md` when that file exists.

A prerelease tag such as `v0.8.0-rc.1` pushes only `0.8.0-rc.1` and creates a prerelease. Pushes to `main` publish `main` and the commit SHA, never `latest`.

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
