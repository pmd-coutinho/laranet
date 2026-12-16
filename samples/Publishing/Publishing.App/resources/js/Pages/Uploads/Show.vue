<script setup lang="ts">
import AppLayout from '../../Layouts/AppLayout.vue'
import { trans } from '../../i18n'
import type { UploadsShowPage } from '../../types/inertia.generated'

const props = defineProps<UploadsShowPage>()
</script>

<template>
  <AppLayout :title="trans('messages.uploads.show.title')">
    <dl>
      <dt>{{ trans('messages.uploads.show.name') }}</dt><dd class="file-name">{{ props.file.name }}</dd>
      <dt>{{ trans('messages.uploads.show.size') }}</dt><dd class="file-size">{{ props.file.size }}</dd>
      <dt>{{ trans('messages.uploads.show.sha256') }}</dt><dd class="file-sha256">{{ props.file.sha256 }}</dd>
      <dt>{{ trans('messages.uploads.show.note') }}</dt><dd class="note">{{ props.file.note }}</dd>
    </dl>
  </AppLayout>
</template>
