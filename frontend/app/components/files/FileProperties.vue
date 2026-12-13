<template>
	<div class="flex flex-col gap-4" data-testid="file-properties">
		<section v-for="(group, index) in groups" :key="group.id" :class="index ? 'border-t border-default pt-4' : undefined" :data-testid="`properties-${group.id}`">
			<h3 class="mb-2 text-sm font-medium text-highlighted">
				{{ t(`fileDetail.properties.${group.id}`) }}
			</h3>
			<dl class="grid grid-cols-[7rem_minmax(0,1fr)] gap-x-4 gap-y-2 text-sm tabular-nums items-baseline">
				<template v-for="row in group.rows" :key="row.label">
					<dt class="text-muted">
						{{ row.label }}
					</dt>
					<dd class="select-text break-words" :data-testid="row.testid">
						{{ row.value }}
					</dd>
				</template>
			</dl>
		</section>
	</div>
</template>

<script setup lang="ts">
const props = defineProps<{ file: FileDetail }>()

const { t, n, locale } = useI18n()

interface Row { label: string, value: string, testid?: string }

const groups = computed(() => {
	const f = props.file
	const media = f.media
	const video = !!media?.videoCodec || f.mimeType.startsWith('video/')
	const audioOnly = !video && (!!media || f.mimeType.startsWith('audio/'))
	const duration = formatMediaDuration(media?.durationMs)
	const dimensions = f.width && f.height ? t('fileDetail.dimensionsValue', { width: f.width, height: f.height }) : null

	const general: Row[] = [
		{ label: t('fileDetail.type'), value: f.mimeType, testid: 'file-type' },
		{ label: t('fileDetail.size'), value: formatBytes(f.size), testid: 'file-size' },
	]
	if (f.originalName && f.originalName !== f.name) general.push({ label: t('fileDetail.originalName'), value: f.originalName, testid: 'file-original-name' })
	if (media?.bitrate) general.push({ label: t('fileDetail.bitrate'), value: formatBitrate(media.bitrate, locale.value), testid: 'file-bitrate' })

	const image: Row[] = []
	if (!video && !audioOnly && dimensions) image.push({ label: t('fileDetail.dimensions'), value: dimensions, testid: 'file-dimensions' })

	const videoRows: Row[] = []
	if (video) {
		if (dimensions) videoRows.push({ label: t('fileDetail.dimensions'), value: dimensions, testid: 'file-dimensions' })
		if (duration) videoRows.push({ label: t('fileDetail.duration'), value: duration, testid: 'file-duration' })
		if (media?.frameRate) videoRows.push({ label: t('fileDetail.frameRate'), value: t('fileDetail.frameRateValue', { rate: n(media.frameRate, { maximumFractionDigits: 2 }) }), testid: 'file-frame-rate' })
		if (media?.videoCodec) videoRows.push({ label: t('fileDetail.properties.codec'), value: codecName(media.videoCodec), testid: 'file-video-codec' })
	}

	const audio: Row[] = []
	if (video && media?.hasAudio === false) {
		audio.push({ label: t('fileDetail.properties.track'), value: t('fileDetail.properties.noAudio'), testid: 'file-no-audio' })
	}
	else {
		if (media?.audioCodec) audio.push({ label: t('fileDetail.properties.codec'), value: codecName(media.audioCodec), testid: 'file-audio-codec' })
		if (media?.audioChannels) audio.push({ label: t('fileDetail.properties.channels'), value: channels(media.audioChannels), testid: 'file-channels' })
		if (media?.sampleRate) audio.push({ label: t('fileDetail.properties.sampleRate'), value: t('fileDetail.properties.sampleRateValue', { rate: n(media.sampleRate / 1000, { maximumFractionDigits: 1 }) }), testid: 'file-sample-rate' })
		if (audioOnly && duration) audio.push({ label: t('fileDetail.duration'), value: duration, testid: 'file-duration' })
	}

	const capture: Row[] = []
	if (f.takenAt) capture.push({ label: t(media ? 'fileDetail.recorded' : 'fileDetail.taken'), value: formatTakenAt(f.takenAt), testid: 'file-taken' })

	return [
		{ id: 'general', rows: general },
		{ id: 'image', rows: image },
		{ id: 'video', rows: videoRows },
		{ id: 'audio', rows: audio },
		{ id: 'capture', rows: capture },
	].filter(g => g.rows.length)
})

function channels(count: number) {
	if (count === 1) return t('fileDetail.properties.mono')
	if (count === 2) return t('fileDetail.properties.stereo')
	return t('fileDetail.properties.channelsValue', { n: count })
}
</script>
