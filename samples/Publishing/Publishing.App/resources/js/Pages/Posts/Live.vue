<script setup lang="ts">
import { Deferred, Link, usePage } from '@inertiajs/vue3'
import { echo } from '@laravel/echo-vue'
import { onMounted, onUnmounted, ref } from 'vue'
import AppLayout from '../../Layouts/AppLayout.vue'
import { trans } from '../../i18n'
import type { PostsLivePage } from '../../types/inertia.generated'

// M12: `latest` and `drafts` are Inertia live props: the server lists their channels and events in the page's
// liveProps, and Inertia's Echo transport keeps them current (a PostPublished event carries the new list; a
// DraftSaved event makes the page reload its drafts). Who is reading comes from the posts.live presence channel.
const props = defineProps<PostsLivePage>()
const page = usePage()

type Reader = { id: number; name: string }
const readers = ref<Reader[]>([])
const status = ref('connecting')

// Joined after mounting, so server-side rendering never touches Echo; left when the page goes away.
onMounted(() => {
  if (!page.props.auth.user) return
  echo().join('posts.live')
    .here((members: Reader[]) => { readers.value = members; status.value = 'connected' })
    .joining((member: Reader) => { readers.value = [...readers.value.filter((r) => r.id !== member.id), member] })
    .leaving((member: Reader) => { readers.value = readers.value.filter((r) => r.id !== member.id) })
    .error(() => { status.value = 'denied' })
})
onUnmounted(() => {
  if (page.props.auth.user) echo().leave('posts.live')
})
</script>

<template>
  <AppLayout :title="trans('messages.posts.live.title')">
    <section>
      <h2>{{ trans('messages.posts.live.latest') }}</h2>
      <ul class="latest">
        <li v-for="post in props.latest" :key="post.slug">{{ trans('messages.posts.by', { title: post.title, author: post.author }) }}</li>
        <li v-if="props.latest.length === 0" class="none">{{ trans('messages.posts.live.none') }}</li>
      </ul>
    </section>
    <section v-if="page.props.auth.user">
      <h2>{{ trans('messages.posts.live.readers') }}</h2>
      <ul class="readers" :data-status="status">
        <li v-for="reader in readers" :key="reader.id" :data-reader-id="reader.id">{{ reader.name }}</li>
      </ul>
    </section>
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
          <li v-if="props.drafts.length === 0" class="none">{{ trans('messages.posts.live.no_drafts') }}</li>
        </ul>
      </template>
    </Deferred>
  </AppLayout>
</template>
