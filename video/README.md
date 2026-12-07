# Avenvail launch film

A 90-second launch film made with [Remotion](https://www.remotion.dev). Every product shot is a capture of the real app:
the static public demo for the library, workflow and sharing scenes, and a throwaway Avenvail container for the public
share and upload pages.

## Layout

- `src/timing.json` holds the scene boundaries and every cue in seconds. Scenes and the score both read it, so moving a
  cue moves the picture and the music together.
- `src/tokens.ts` holds the brand colours, fonts, type scale and easings.
- `src/scenes/` has one component per scene; `src/components/` has the shared pieces (camera, cursor, app window,
  captions, logo).
- `src/soundtrack.ts` names the music file. Swap the score by dropping a file into `public/music/` and changing `src`.
- `public/captures/` holds the captured screens and `manifest.json` with the element boxes the camera and cursor aim at.

## Making it

```sh
pnpm install

# 1. Captures (only needed when the UI changes)
cd ../frontend && pnpm demo:generate && node demo/scripts/serve.mjs &   # demo on :4180
cd ../video
docker compose -f capture/compose.yaml down && docker compose -f capture/compose.yaml up -d
pnpm capture            # ONLY=library|workflow|catalog|sharing|public to redo one group

# 2. Score (only needed when timing.json changes)
pnpm score

# 3. Preview and render
pnpm studio
pnpm render             # 3840x2160 to out/avenvail-launch.mp4
pnpm render:1080        # 1920x1080
```

In a container without a system Chrome, set `CHROMIUM_PATH` for both capture and render. Always start the capture
instance fresh: the script creates users, shares and upload links and expects an empty instance.

## Music

`public/music/score.mp3` is an original score synthesized by `scripts/score.mjs` from `timing.json` (no samples, no
third-party audio), so it is owned by the project and free to use anywhere. It builds through the library scene, peaks
on the workflow run with one bell per completed step, breaks down for the ownership scene and resolves on the closing
logo. Replace it with a licensed track through `src/soundtrack.ts`; keep the license next to the file.

## Content

- Photos are the CC0 Wikimedia images listed in `website/screenshots/photos.json`, by way of the demo seed.
- The receipt, its merchant, the people and the share names are invented.
- The workflow is the "Extract receipt details" template extended with Load content, Extract text, Add tags and Send
  notification. Its OCR and AI results come from the demo's simulated run.
- Docker and GitHub marks are from Simple Icons (CC0) and shown small, as references only.
