<script setup lang="ts">
import { Deferred, InfiniteScroll, Link, usePoll } from '@inertiajs/vue3'
import AppLayout from '../../Layouts/AppLayout.vue'
import { trans, transChoice } from '../../i18n'
import type { PostsIndexPage } from '../../types/inertia.generated'

// published: an infinite-scroll prop (each next page is merged by the client); drafts: deferred to a second
// request; authors: a once prop, kept by the client across visits; stats: refreshed every 10 seconds.
const props = defineProps<PostsIndexPage>()

usePoll(10_000, { only: ['stats'] })
</script>

<template>
  <AppLayout :title="trans('messages.posts.title')">
    <p class="stats">
      {{ trans('messages.inertia.stats', { published: props.stats.published, drafts: props.stats.drafts, authors: props.authors.length }) }}
      ({{ trans('messages.inertia.checked') }} <time :datetime="props.stats.checkedAt">{{ props.stats.checkedAt }}</time>).
    </p>
    <h2>{{ trans('messages.posts.published') }}</h2>
    <p class="published-count">{{ transChoice('messages.posts.count', props.stats.published) }}</p>
    <InfiniteScroll data="published" items-element="#published" :buffer="200">
      <ul id="published" class="published">
        <li v-for="post in props.published.data" :key="post.slug">{{ trans('messages.posts.by', { title: post.title, author: post.author }) }}</li>
      </ul>
      <template #loading>
        <p class="loading">{{ trans('messages.inertia.loading_posts') }}</p>
      </template>
    </InfiniteScroll>
    <Deferred data="drafts">
      <template #fallback>
        <p class="loading drafts-loading">{{ trans('messages.inertia.loading_drafts') }}</p>
      </template>
      <template v-if="props.drafts">
        <h2>{{ trans('messages.posts.your_drafts') }}</h2>
        <ul class="drafts">
          <li v-for="draft in props.drafts" :key="draft.slug">
            <Link :href="`/inertia/posts/${draft.slug}/edit`">{{ draft.title }}</Link>
          </li>
          <li v-if="props.drafts.length === 0" class="none">{{ trans('messages.posts.no_drafts') }}</li>
        </ul>
      </template>
    </Deferred>
  </AppLayout>
</template>
