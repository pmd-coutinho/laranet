<script setup lang="ts">
import { Deferred, InfiniteScroll, Link, usePoll } from '@inertiajs/vue3'
import AppLayout from '../../Layouts/AppLayout.vue'
import type { PostsIndexPage } from '../../types/inertia.generated'

// published: an infinite-scroll prop (each next page is merged by the client); drafts: deferred to a second
// request; authors: a once prop, kept by the client across visits; stats: refreshed every 10 seconds.
const props = defineProps<PostsIndexPage>()

usePoll(10_000, { only: ['stats'] })
</script>

<template>
  <AppLayout title="Posts">
    <p class="stats">
      {{ props.stats.published }} published, {{ props.stats.drafts }} drafts, by {{ props.authors.length }} authors
      (checked <time :datetime="props.stats.checkedAt">{{ props.stats.checkedAt }}</time>).
    </p>
    <h2>Published</h2>
    <InfiniteScroll data="published" items-element="#published" :buffer="200">
      <ul id="published" class="published">
        <li v-for="post in props.published.data" :key="post.slug">{{ post.title }} by {{ post.author }}</li>
      </ul>
      <template #loading>
        <p class="loading">Loading more posts…</p>
      </template>
    </InfiniteScroll>
    <Deferred data="drafts">
      <template #fallback>
        <p class="loading drafts-loading">Loading your drafts…</p>
      </template>
      <template v-if="props.drafts">
        <h2>Your drafts</h2>
        <ul class="drafts">
          <li v-for="draft in props.drafts" :key="draft.slug">
            <Link :href="`/inertia/posts/${draft.slug}/edit`">{{ draft.title }}</Link>
          </li>
          <li v-if="props.drafts.length === 0" class="none">No drafts yet.</li>
        </ul>
      </template>
    </Deferred>
  </AppLayout>
</template>
