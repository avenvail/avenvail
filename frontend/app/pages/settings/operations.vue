<script setup lang="ts">
definePageMeta({ admin: true })

const { t, te } = useI18n()
const toast = useToast()

const overview = ref<JobOverview | null>(null)
const failed = ref<JobItem[]>([])
const loadError = ref<unknown>(null)
const refreshing = ref(false)
const busy = ref<string | null>(null)

async function load() {
  refreshing.value = true
  try {
    const [o, f] = await Promise.all([
      api<JobOverview>('/api/v1/jobs/overview'),
      api<{ items: JobItem[] }>('/api/v1/jobs?state=failed'),
    ])
    overview.value = o
    failed.value = f.items
    loadError.value = null
  }
  catch (e) {
    loadError.value = e
  }
  finally {
    refreshing.value = false
  }
}
await load()

let timer: ReturnType<typeof setInterval> | undefined
onMounted(() => { timer = setInterval(load, 10_000) })
onUnmounted(() => clearInterval(timer))

function jobName(type: string) {
  if (type.startsWith('process:')) return t('operations.processorJob', { id: type.slice('process:'.length) })
  return te(`operations.types.${type}.name`) ? t(`operations.types.${type}.name`) : type
}

function jobDescription(type: string) {
  return te(`operations.types.${type}.description`) ? t(`operations.types.${type}.description`) : null
}

function every(seconds: number) {
  if (seconds % 86_400 === 0) return t('operations.every.days', { n: seconds / 86_400 }, seconds / 86_400)
  if (seconds % 3_600 === 0) return t('operations.every.hours', { n: seconds / 3_600 }, seconds / 3_600)
  const minutes = Math.max(1, Math.round(seconds / 60))
  return t('operations.every.minutes', { n: minutes }, minutes)
}

const counts = computed(() => overview.value
  ? [
      { key: 'queued', value: overview.value.counts.queued },
      { key: 'running', value: overview.value.counts.running },
      { key: 'failed', value: overview.value.counts.failed },
    ]
  : [])

async function act(id: string, request: () => Promise<unknown>, title: string) {
  busy.value = id
  try {
    await request()
    toast.add({ title, color: 'success', icon: 'i-lucide-check' })
    await load()
  }
  catch (e) {
    toast.add({ title: problemMessage(e), color: 'error', icon: 'i-lucide-circle-alert' })
  }
  finally {
    busy.value = null
  }
}

const runNow = (job: RecurringJobItem) =>
  act(job.type, () => api(`/api/v1/jobs/recurring/${job.type}/run`, { method: 'POST' }), t('operations.started', { name: jobName(job.type) }))

const retry = (job: JobItem) =>
  act(job.id, () => api(`/api/v1/jobs/${job.id}/retry`, { method: 'POST' }), t('operations.retried', { name: jobName(job.type) }))

const remove = (job: JobItem) =>
  act(job.id, () => api(`/api/v1/jobs/${job.id}`, { method: 'DELETE' }), t('operations.removed'))
</script>

<template>
  <section class="space-y-8">
    <AppSectionHeader :title="t('operations.title')" :description="t('operations.intro')">
      <UButton icon="i-lucide-refresh-cw" color="neutral" variant="outline" :loading="refreshing" @click="load">
        {{ t('operations.refresh') }}
      </UButton>
    </AppSectionHeader>

    <UAlert v-if="loadError" color="error" variant="subtle" :title="t('operations.loadError')" :description="problemMessage(loadError)" />

    <template v-if="overview">
      <dl class="grid grid-cols-3 divide-x divide-default border border-default rounded-md" data-testid="job-counts">
        <div v-for="c in counts" :key="c.key" class="px-4 py-3">
          <dt class="text-meta text-muted">
            {{ t(`operations.counts.${c.key}`) }}
          </dt>
          <dd class="text-lg font-semibold tabular-nums" :class="c.key === 'failed' && c.value > 0 ? 'text-error' : 'text-highlighted'">
            {{ c.value }}
          </dd>
        </div>
      </dl>

      <div class="space-y-3">
        <h3 class="font-semibold text-highlighted">
          {{ t('operations.scheduledTitle') }}
        </h3>
        <ul class="divide-y divide-default border border-default rounded-md" data-testid="recurring-jobs">
          <li v-for="job in overview.recurring" :key="job.type" class="flex items-start gap-3 px-3 py-2.5">
            <UIcon name="i-lucide-calendar-clock" class="size-4 mt-0.5 shrink-0 text-muted" />
            <div class="min-w-0 flex-1">
              <div class="flex flex-wrap items-center gap-x-2 gap-y-1">
                <span class="font-medium text-highlighted">{{ jobName(job.type) }}</span>
                <UBadge color="neutral" variant="subtle" size="sm">
                  {{ every(job.intervalSeconds) }}
                </UBadge>
                <UBadge v-if="job.running" color="info" variant="subtle" size="sm" icon="i-lucide-loader">
                  {{ t('operations.runningNow') }}
                </UBadge>
                <UBadge v-else-if="job.lastState === 'failed'" color="error" variant="subtle" size="sm">
                  {{ t('operations.lastFailed') }}
                </UBadge>
              </div>
              <p v-if="jobDescription(job.type)" class="text-muted">
                {{ jobDescription(job.type) }}
              </p>
              <p class="text-meta text-muted tabular-nums">
                {{ job.lastRunAt ? t('operations.lastRun', { date: formatDate(job.lastRunAt) }) : t('operations.neverRun') }}
                <template v-if="job.nextRunAt && !job.running">
                  · {{ t('operations.nextRun', { date: formatDate(job.nextRunAt) }) }}
                </template>
              </p>
            </div>
            <UButton
              icon="i-lucide-play" color="neutral" variant="outline" size="sm"
              :disabled="job.running" :loading="busy === job.type"
              @click="runNow(job)"
            >
              {{ t('operations.runNow') }}
            </UButton>
          </li>
        </ul>
      </div>

      <div class="space-y-3">
        <h3 class="font-semibold text-highlighted">
          {{ t('operations.failedTitle') }}
        </h3>
        <UEmpty v-if="failed.length === 0" icon="i-lucide-circle-check" :title="t('operations.emptyTitle')" :description="t('operations.emptyDescription')" />
        <ul v-else class="divide-y divide-default border border-default rounded-md" data-testid="failed-jobs">
          <li v-for="job in failed" :key="job.id" class="flex items-start gap-3 px-3 py-2.5">
            <UIcon name="i-lucide-circle-alert" class="size-4 mt-0.5 shrink-0 text-error" />
            <div class="min-w-0 flex-1 space-y-1">
              <span class="font-medium text-highlighted">{{ jobName(job.type) }}</span>
              <p v-if="job.lastError" class="font-mono text-code text-muted break-words line-clamp-3">
                {{ job.lastError }}
              </p>
              <p class="text-meta text-muted tabular-nums">
                {{ t('operations.failedAt', { date: formatDate(job.completedAt), n: job.attempts }, job.attempts) }}
              </p>
            </div>
            <div class="flex shrink-0 gap-1">
              <UButton
                icon="i-lucide-rotate-ccw" color="neutral" variant="outline" size="sm"
                :loading="busy === job.id" :aria-label="t('operations.retryFor', { name: jobName(job.type) })"
                @click="retry(job)"
              >
                {{ t('common.retry') }}
              </UButton>
              <UButton
                icon="i-lucide-x" color="neutral" variant="ghost" size="sm"
                :disabled="busy === job.id" :aria-label="t('operations.removeFor', { name: jobName(job.type) })"
                @click="remove(job)"
              />
            </div>
          </li>
        </ul>
      </div>
    </template>
  </section>
</template>
