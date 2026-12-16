<script setup lang="ts">
import { router, useForm } from '@inertiajs/vue3'
import { computed, ref } from 'vue'
import AppLayout from '../../Layouts/AppLayout.vue'
import { trans } from '../../i18n'
import type { PostsEditPage } from '../../types/inertia.generated'

// The editor's history entries are encrypted by the server (encryptHistory), and sign-out sends clearHistory, so
// Back after sign-out cannot show the draft.
const props = defineProps<PostsEditPage>()
const form = useForm({ title: props.post.title, body: props.post.body })

// M12: `post` is a live prop. When the draft is saved in another tab, Inertia reloads it here; the form keeps what
// is being typed, and a notice offers the saved version instead.
const loaded = ref({ title: props.post.title, body: props.post.body })
const changedElsewhere = computed(() => props.post.title !== loaded.value.title || props.post.body !== loaded.value.body)

function save() {
  const saving = { title: form.title, body: form.body }
  form.put(`/inertia/posts/${props.post.slug}`, { preserveScroll: true, onSuccess: () => { loaded.value = saving } })
}

function loadSaved() {
  form.title = props.post.title
  form.body = props.post.body
  loaded.value = { title: props.post.title, body: props.post.body }
}

function publish() {
  router.post(`/inertia/posts/${props.post.slug}/publish`)
}
</script>

<template>
  <AppLayout :title="trans('messages.posts.edit.title')">
    <p v-if="changedElsewhere" class="changed" role="alert">
      {{ trans('messages.posts.edit.changed') }}
      <button type="button" class="inline" @click="loadSaved">{{ trans('messages.posts.edit.load_saved') }}</button>
    </p>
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
