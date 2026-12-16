<script setup lang="ts">
import { useForm } from '@inertiajs/vue3'
import AppLayout from '../../Layouts/AppLayout.vue'
import { trans } from '../../i18n'
import type { ResetPasswordPage } from '../../types/inertia.generated'

// M17 phase 2: Breeze's ResetPassword page, reached from the link in the reset mail.
const props = defineProps<ResetPasswordPage>()
const form = useForm({ token: props.token, email: props.email, password: '', password_confirmation: '' })

function submit() {
  form.post('/inertia/reset-password', { onFinish: () => form.reset('password', 'password_confirmation') })
}
</script>

<template>
  <AppLayout :title="trans('messages.account.reset.title')">
    <form @submit.prevent="submit">
      <label>{{ trans('messages.fields.email') }} <input v-model="form.email" type="email" name="email" autocomplete="username"></label>
      <p v-if="form.errors.email" class="error" data-field="email">{{ form.errors.email }}</p>
      <label>{{ trans('messages.fields.password') }} <input v-model="form.password" type="password" name="password" autocomplete="new-password"></label>
      <p v-if="form.errors.password" class="error" data-field="password">{{ form.errors.password }}</p>
      <label>{{ trans('messages.fields.password_confirmation') }} <input v-model="form.password_confirmation" type="password" name="password_confirmation" autocomplete="new-password"></label>
      <button type="submit" :disabled="form.processing">{{ trans('messages.account.reset.submit') }}</button>
    </form>
  </AppLayout>
</template>
