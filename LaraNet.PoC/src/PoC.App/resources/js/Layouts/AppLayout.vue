<script setup lang="ts">
import { Head, Link, router, usePage } from '@inertiajs/vue3'
import { computed, onUnmounted, ref, watch } from 'vue'
import { switchLocale, trans } from '../i18n'

// The Vue twin of Views/layouts/app.blade.html: navigation, the signed-in author, the language switch, the flash
// message and the title.
const props = defineProps<{ title: string }>()

const page = usePage()
const user = computed(() => page.props.auth.user)
const appName = computed(() => trans('messages.app.name'))
const fullTitle = computed(() => (props.title === appName.value ? appName.value : `${props.title} · ${appName.value}`))

// M14: the language switch posts the chosen locale; the server keeps it in the session and redirects back, and that
// visit brings the page's props and the new locale's lines in one response.
const locale = ref(page.props.locale)
// It follows the page's locale: a page restored by Back reloads its props in the current language (see installI18n).
watch(() => page.props.locale, (current) => { locale.value = current })
function switchLanguage() {
  switchLocale(locale.value)
}

// Flash data belongs to one response. Partial reloads (infinite scroll, polling) answer with no flash data, so the
// message is kept until the next full visit instead of disappearing when the next page of posts arrives.
const status = ref(page.flash.status)
onUnmounted(router.on('flash', (event) => { status.value = event.detail.flash.status }))
onUnmounted(router.on('start', (event) => {
  if (event.detail.visit.only.length === 0 && !event.detail.visit.prefetch) status.value = undefined
}))
</script>

<template>
  <Head :title="fullTitle" />
  <nav>
    <Link href="/inertia">{{ trans('messages.nav.home') }}</Link>
    <Link href="/inertia/posts" prefetch>{{ trans('messages.nav.posts') }}</Link>
    <template v-if="user">
      <Link href="/inertia/posts/create">{{ trans('messages.nav.new_draft') }}</Link>
      <span class="user" :data-user-id="user.id">{{ user.name }}</span>
      <Link href="/inertia/logout" method="post" as="button" class="inline">{{ trans('messages.nav.sign_out') }}</Link>
    </template>
    <Link v-else href="/inertia/login">{{ trans('messages.nav.sign_in') }}</Link>
    <form class="inline locale" @submit.prevent="switchLanguage">
      <label>{{ trans('messages.nav.language') }}
        <select v-model="locale" name="locale">
          <option value="en">{{ trans('messages.locales.en') }}</option>
          <option value="pt">{{ trans('messages.locales.pt') }}</option>
        </select>
      </label>
      <button type="submit">{{ trans('messages.nav.switch') }}</button>
    </form>
  </nav>
  <main>
    <p v-if="status" class="flash" role="status">{{ status }}</p>
    <h1>{{ title }}</h1>
    <slot />
  </main>
</template>
