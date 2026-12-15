<script setup lang="ts">
import { Link } from '@inertiajs/vue3'
import AppLayout from '../Layouts/AppLayout.vue'
import type { HomePage } from '../types/inertia.generated'

const props = defineProps<HomePage>()
</script>

<template>
  <AppLayout title="LaraNet Publishing">
    <p>
      A small publishing app on {{ props.framework }}, as Vue pages through Inertia. Sign in as any seeded author (for
      example <code>ada@laranet.dev</code>) with the sample password.
    </p>
    <p><Link href="/inertia/uploads">Upload a file</Link></p>
    <p v-if="props.hasPosts"><Link href="/inertia/posts">Browse the posts</Link></p>
  </AppLayout>
</template>
