import { Config } from '@remotion/cli/config'

Config.setVideoImageFormat('png')
Config.setCodec('h264')
Config.setCrf(14)
Config.setPixelFormat('yuv420p')
Config.setConcurrency(Number(process.env.RENDER_CONCURRENCY) || null)
if (process.env.CHROMIUM_PATH) Config.setBrowserExecutable(process.env.CHROMIUM_PATH)
Config.setEntryPoint('src/index.ts')
