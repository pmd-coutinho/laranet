<script setup lang="ts">
import { Head, Link } from '@inertiajs/vue3'
import type { ErrorPageProps } from '../types/inertia.generated'
import { trans } from '../i18n'

// The /inertia error page (403, 404, 409, 419, 500, ...): the same title and message as the Blade error page, in
// the request's language (the server translates them).
const props = defineProps<ErrorPageProps>()
</script>

<template>
  <Head :title="`${props.status} ${props.title}`" />
  <main class="error-page">
    <h1>{{ props.status }} | {{ props.title }}</h1>
    <p>{{ props.message }}</p>
    <p><Link href="/inertia">{{ trans('messages.errors.home') }}</Link></p>
  </main>
</template>
