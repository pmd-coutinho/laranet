<script setup lang="ts">
import { router, useForm } from '@inertiajs/vue3'
import AppLayout from '../../Layouts/AppLayout.vue'
import { trans } from '../../i18n'
import type { PostsEditPage } from '../../types/inertia.generated'

// The editor's history entries are encrypted by the server (encryptHistory), and sign-out sends clearHistory, so
// Back after sign-out cannot show the draft.
const props = defineProps<PostsEditPage>()
const form = useForm({ title: props.post.title, body: props.post.body })

function save() {
  form.put(`/inertia/posts/${props.post.slug}`, { preserveScroll: true })
}

function publish() {
  router.post(`/inertia/posts/${props.post.slug}/publish`)
}
</script>

<template>
  <AppLayout :title="trans('messages.posts.edit.title')">
    <form @submit.prevent="save">
      <label>{{ trans('messages.fields.title') }} <input v-model="form.title" name="title"></label>
      <p v-if="form.errors.title" class="error" data-field="title">{{ form.errors.title }}</p>
      <label>{{ trans('messages.fields.body') }} <textarea v-model="form.body" name="body" /></label>
      <p v-if="form.errors.body" class="error" data-field="body">{{ form.errors.body }}</p>
      <button type="submit" :disabled="form.processing">{{ trans('messages.posts.edit.submit') }}</button>
    </form>
    <button v-if="props.canPublish" type="button" class="publish" @click="publish">{{ trans('messages.posts.edit.publish') }}</button>
  </AppLayout>
</template>
