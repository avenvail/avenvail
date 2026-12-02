<template>
  <div class="lg:grid lg:grid-cols-[var(--docs-nav-width)_minmax(0,1fr)]">
    <aside class="hidden lg:block sticky top-(--ui-header-height) h-[calc(100dvh-var(--ui-header-height))] border-e border-default" aria-label="Documentation">
      <DocsNavigation class="h-full overflow-y-auto overscroll-contain px-4 xl:px-6 py-6" />
    </aside>

    <main id="content" class="min-w-0 min-h-[calc(100dvh-var(--ui-header-height))]">
      <slot />
    </main>
  </div>
</template>
