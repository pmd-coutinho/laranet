<script setup lang="ts">
import { useForm } from '@inertiajs/vue3'
import AppLayout from '../../Layouts/AppLayout.vue'
import type { UploadsCreatePage } from '../../types/inertia.generated'

const props = defineProps<UploadsCreatePage>()
const form = useForm<{ attachment: File | null; note: string }>({ attachment: null, note: '' })

function pick(event: Event) {
  form.attachment = (event.target as HTMLInputElement).files?.[0] ?? null
}
</script>

<template>
  <AppLayout title="Upload">
    <form @submit.prevent="form.post('/inertia/uploads')">
      <label>File <input type="file" name="attachment" @change="pick"></label>
      <p v-if="form.errors.attachment" class="error" data-field="attachment">{{ form.errors.attachment }}</p>
      <label>Note <input v-model="form.note" name="note"></label>
      <progress v-if="form.progress" :value="form.progress.percentage" max="100" />
      <button type="submit" :disabled="form.processing">Upload</button>
    </form>
    <p class="hint">Files up to {{ Math.floor(props.maxUploadBytes / 1024 / 1024) }} MB.</p>
  </AppLayout>
</template>
