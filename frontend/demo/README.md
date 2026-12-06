# Public demo

The dashboard as a static site with the API answered in the browser, deployed to [demo.avenvail.dev](https://demo.avenvail.dev).

```bash
pnpm demo:generate            # build with this layer
node demo/scripts/serve.mjs   # http://127.0.0.1:4180
pnpm demo:e2e                 # smoke test
pnpm demo:snapshot            # refresh public/demo-seed.json from a running instance
```

How it works, refreshing the sample data and deploying: [Public demo](https://docs.avenvail.dev/development/demo).

The photos in `public/demo-files/` are resized copies of the public domain (CC0) Wikimedia Commons images listed, with their sources and authors, in `website/screenshots/photos.json`. Everything else in the sample library is invented.
