<script setup lang="ts">
import { Link } from '@inertiajs/vue3'
import AppLayout from '../Layouts/AppLayout.vue'
import { trans } from '../i18n'
import type { HomePage } from '../types/inertia.generated'

const props = defineProps<HomePage>()
</script>

<template>
  <AppLayout :title="trans('messages.app.name')">
    <p class="intro">{{ trans('messages.inertia.intro', { framework: props.framework, email: 'ada@laranet.dev' }) }}</p>
    <p><Link href="/inertia/uploads">{{ trans('messages.home.upload') }}</Link></p>
    <p v-if="props.hasPosts"><Link href="/inertia/posts">{{ trans('messages.inertia.browse') }}</Link></p>
  </AppLayout>
</template>
