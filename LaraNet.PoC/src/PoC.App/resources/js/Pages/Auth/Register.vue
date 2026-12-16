<script setup lang="ts">
import { Link, useForm } from '@inertiajs/vue3'
import AppLayout from '../../Layouts/AppLayout.vue'
import { trans } from '../../i18n'

// M17 phase 2: Breeze's Register page.
const form = useForm({ name: '', email: '', password: '', password_confirmation: '' })

function submit() {
  form.post('/inertia/register', { onFinish: () => form.reset('password', 'password_confirmation') })
}
</script>

<template>
  <AppLayout :title="trans('messages.account.register.title')">
    <form @submit.prevent="submit">
      <label>{{ trans('messages.fields.name') }} <input v-model="form.name" type="text" name="name" autocomplete="name"></label>
      <p v-if="form.errors.name" class="error" data-field="name">{{ form.errors.name }}</p>
      <label>{{ trans('messages.fields.email') }} <input v-model="form.email" type="email" name="email" autocomplete="username"></label>
      <p v-if="form.errors.email" class="error" data-field="email">{{ form.errors.email }}</p>
      <label>{{ trans('messages.fields.password') }} <input v-model="form.password" type="password" name="password" autocomplete="new-password"></label>
      <p v-if="form.errors.password" class="error" data-field="password">{{ form.errors.password }}</p>
      <label>{{ trans('messages.fields.password_confirmation') }} <input v-model="form.password_confirmation" type="password" name="password_confirmation" autocomplete="new-password"></label>
      <button type="submit" :disabled="form.processing">{{ trans('messages.account.register.submit') }}</button>
    </form>
    <p><Link href="/inertia/login">{{ trans('messages.account.register.already') }}</Link></p>
  </AppLayout>
</template>
