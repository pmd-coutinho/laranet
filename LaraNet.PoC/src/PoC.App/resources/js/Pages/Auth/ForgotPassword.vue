<script setup lang="ts">
import { useForm } from '@inertiajs/vue3'
import AppLayout from '../../Layouts/AppLayout.vue'
import { trans } from '../../i18n'

// M17 phase 2: Breeze's ForgotPassword page. The broker's status is the flash message, or the email error.
const form = useForm({ email: '' })

function submit() {
  form.post('/inertia/forgot-password')
}
</script>

<template>
  <AppLayout :title="trans('messages.account.forgot.title')">
    <p>{{ trans('messages.account.forgot.intro') }}</p>
    <form @submit.prevent="submit">
      <label>{{ trans('messages.fields.email') }} <input v-model="form.email" type="email" name="email" autocomplete="username"></label>
      <p v-if="form.errors.email" class="error" data-field="email">{{ form.errors.email }}</p>
      <button type="submit" :disabled="form.processing">{{ trans('messages.account.forgot.submit') }}</button>
    </form>
  </AppLayout>
</template>
