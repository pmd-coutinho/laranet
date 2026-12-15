<script setup lang="ts">
import { Head, Link, router, usePage } from '@inertiajs/vue3'
import { computed, onUnmounted, ref } from 'vue'

// The Vue twin of Views/layouts/app.blade.html: navigation, the signed-in author, the flash message and the title.
defineProps<{ title: string }>()

const page = usePage()
const user = computed(() => page.props.auth.user)

// Flash data belongs to one response. Partial reloads (infinite scroll, polling) answer with no flash data, so the
// message is kept until the next full visit instead of disappearing when the next page of posts arrives.
const status = ref(page.flash.status)
onUnmounted(router.on('flash', (event) => { status.value = event.detail.flash.status }))
onUnmounted(router.on('start', (event) => {
  if (event.detail.visit.only.length === 0 && !event.detail.visit.prefetch) status.value = undefined
}))
</script>

<template>
  <Head :title="title" />
  <nav>
    <Link href="/inertia">Home</Link>
    <Link href="/inertia/posts" prefetch>Posts</Link>
    <template v-if="user">
      <Link href="/inertia/posts/create">New draft</Link>
      <span class="user" :data-user-id="user.id">{{ user.name }}</span>
      <Link href="/inertia/logout" method="post" as="button" class="inline">Sign out</Link>
    </template>
    <Link v-else href="/inertia/login">Sign in</Link>
  </nav>
  <main>
    <p v-if="status" class="flash" role="status">{{ status }}</p>
    <h1>{{ title }}</h1>
    <slot />
  </main>
</template>
