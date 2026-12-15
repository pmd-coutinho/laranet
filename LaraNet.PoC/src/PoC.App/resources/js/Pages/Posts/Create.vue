<script setup lang="ts">
import { useForm } from '@inertiajs/vue3'
import AppLayout from '../../Layouts/AppLayout.vue'
import { trans } from '../../i18n'
import type { PostsCreatePage } from '../../types/inertia.generated'

// A precognitive form: each field is validated on the server as it changes (Precognition), before the submit.
const props = defineProps<PostsCreatePage>()
const form = useForm('post', '/inertia/posts', { slug: '', title: '', body: '' })
</script>

<template>
  <AppLayout :title="trans('messages.posts.create.title')">
    <form @submit.prevent="form.submit()">
      <label>{{ trans('messages.fields.slug') }} <input v-model="form.slug" name="slug" @change="form.validate('slug')"></label>
      <p v-if="form.errors.slug" class="error" data-field="slug">{{ form.errors.slug }}</p>
      <label>{{ trans('messages.fields.title') }} <input v-model="form.title" name="title" :maxlength="props.maxTitleLength" @change="form.validate('title')"></label>
      <p v-if="form.errors.title" class="error" data-field="title">{{ form.errors.title }}</p>
      <label>{{ trans('messages.fields.body') }} <textarea v-model="form.body" name="body" /></label>
      <p v-if="form.errors.body" class="error" data-field="body">{{ form.errors.body }}</p>
      <button type="submit" :disabled="form.processing">{{ trans('messages.posts.create.submit') }}</button>
      <span v-if="form.validating" class="validating">{{ trans('messages.inertia.checking') }}</span>
    </form>
  </AppLayout>
</template>
