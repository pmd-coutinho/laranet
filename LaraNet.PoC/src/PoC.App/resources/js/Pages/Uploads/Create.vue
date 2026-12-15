<script setup lang="ts">
import { useForm } from '@inertiajs/vue3'
import AppLayout from '../../Layouts/AppLayout.vue'
import { trans } from '../../i18n'
import type { UploadsCreatePage } from '../../types/inertia.generated'

const props = defineProps<UploadsCreatePage>()
const form = useForm<{ attachment: File | null; note: string }>({ attachment: null, note: '' })

function pick(event: Event) {
  form.attachment = (event.target as HTMLInputElement).files?.[0] ?? null
}
</script>

<template>
  <AppLayout :title="trans('messages.uploads.create.title')">
    <form @submit.prevent="form.post('/inertia/uploads')">
      <label>{{ trans('messages.fields.file') }} <input type="file" name="attachment" @change="pick"></label>
      <p v-if="form.errors.attachment" class="error" data-field="attachment">{{ form.errors.attachment }}</p>
      <label>{{ trans('messages.fields.note') }} <input v-model="form.note" name="note"></label>
      <progress v-if="form.progress" :value="form.progress.percentage" max="100" />
      <button type="submit" :disabled="form.processing">{{ trans('messages.uploads.create.submit') }}</button>
    </form>
    <p class="hint">{{ trans('messages.inertia.max_upload', { size: Math.floor(props.maxUploadBytes / 1024 / 1024) }) }}</p>
  </AppLayout>
</template>
