<script setup lang="ts">
import { useForm } from '@inertiajs/vue3'
import AppLayout from '../../Layouts/AppLayout.vue'
import type { PostsCreatePage } from '../../types/inertia.generated'

// A precognitive form: each field is validated on the server as it changes (Precognition), before the submit.
const props = defineProps<PostsCreatePage>()
const form = useForm('post', '/inertia/posts', { slug: '', title: '', body: '' })
</script>

<template>
  <AppLayout title="New draft">
    <form @submit.prevent="form.submit()">
      <label>Slug <input v-model="form.slug" name="slug" @change="form.validate('slug')"></label>
      <p v-if="form.errors.slug" class="error" data-field="slug">{{ form.errors.slug }}</p>
      <label>Title <input v-model="form.title" name="title" :maxlength="props.maxTitleLength" @change="form.validate('title')"></label>
      <p v-if="form.errors.title" class="error" data-field="title">{{ form.errors.title }}</p>
      <label>Body <textarea v-model="form.body" name="body" /></label>
      <p v-if="form.errors.body" class="error" data-field="body">{{ form.errors.body }}</p>
      <button type="submit" :disabled="form.processing">Create draft</button>
      <span v-if="form.validating" class="validating">Checking…</span>
    </form>
  </AppLayout>
</template>
