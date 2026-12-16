<script setup lang="ts">
import { useForm } from '@inertiajs/vue3'
import AppLayout from '../../Layouts/AppLayout.vue'
import { trans } from '../../i18n'

// M17 phase 2: Breeze's ConfirmPassword page (password.confirm).
const form = useForm({ password: '' })

function submit() {
  form.post('/inertia/confirm-password', { onFinish: () => form.reset() })
}
</script>

<template>
  <AppLayout :title="trans('messages.account.confirm.title')">
    <p>{{ trans('messages.account.confirm.intro') }}</p>
    <form @submit.prevent="submit">
      <label>{{ trans('messages.fields.password') }} <input v-model="form.password" type="password" name="password" autocomplete="current-password"></label>
      <p v-if="form.errors.password" class="error" data-field="password">{{ form.errors.password }}</p>
      <button type="submit" :disabled="form.processing">{{ trans('messages.account.confirm.submit') }}</button>
    </form>
  </AppLayout>
</template>
