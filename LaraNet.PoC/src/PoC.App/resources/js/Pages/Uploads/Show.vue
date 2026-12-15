<script setup lang="ts">
import AppLayout from '../../Layouts/AppLayout.vue'
import type { UploadsShowPage } from '../../types/inertia.generated'

const props = defineProps<UploadsShowPage>()
</script>

<template>
  <AppLayout title="Uploaded">
    <dl>
      <dt>Name</dt><dd class="file-name">{{ props.file.name }}</dd>
      <dt>Size</dt><dd class="file-size">{{ props.file.size }}</dd>
      <dt>SHA-256</dt><dd class="file-sha256">{{ props.file.sha256 }}</dd>
      <dt>Note</dt><dd class="note">{{ props.file.note }}</dd>
    </dl>
  </AppLayout>
</template>
