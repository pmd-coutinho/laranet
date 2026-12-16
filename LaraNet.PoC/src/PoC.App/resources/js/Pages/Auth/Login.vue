<script setup lang="ts">
import { Link, useForm } from '@inertiajs/vue3'
import AppLayout from '../../Layouts/AppLayout.vue'
import { trans } from '../../i18n'
import type { LoginPage } from '../../types/inertia.generated'

const props = defineProps<LoginPage>()
const form = useForm({ email: '', password: '', remember: false })

function submit() {
  // Laravel's $request->boolean('remember'): the box is sent as "1" when checked.
  form.transform((data) => ({ email: data.email, password: data.password, remember: data.remember ? '1' : undefined }))
    .post('/inertia/login', { onFinish: () => form.reset('password') })
}
</script>

<template>
  <AppLayout :title="trans('messages.auth.title')">
    <form @submit.prevent="submit">
      <label>{{ trans('messages.fields.email') }} <input v-model="form.email" type="email" name="email" autocomplete="username"></label>
      <p v-if="form.errors.email" class="error" data-field="email">{{ form.errors.email }}</p>
      <label>{{ trans('messages.fields.password') }} <input v-model="form.password" type="password" name="password" autocomplete="current-password"></label>
      <p v-if="form.errors.password" class="error" data-field="password">{{ form.errors.password }}</p>
      <label v-if="props.accountPages"><input v-model="form.remember" type="checkbox" name="remember"> {{ trans('messages.fields.remember') }}</label>
      <button type="submit" :disabled="form.processing">{{ trans('messages.auth.submit') }}</button>
    </form>
    <p v-if="props.accountPages">
      <Link href="/inertia/forgot-password">{{ trans('messages.account.forgot.link') }}</Link> ·
      <Link href="/inertia/register">{{ trans('messages.account.register.link') }}</Link>
    </p>
    <p class="hint">{{ trans('messages.inertia.password_hint', { password: props.demoPassword }) }}</p>
  </AppLayout>
</template>
