<script setup lang="ts">
import { useForm } from '@inertiajs/vue3'
import AppLayout from '../../Layouts/AppLayout.vue'
import type { LoginPage } from '../../types/inertia.generated'

const props = defineProps<LoginPage>()
const form = useForm({ email: '', password: '' })

function submit() {
  form.post('/inertia/login', { onFinish: () => form.reset('password') })
}
</script>

<template>
  <AppLayout title="Sign in">
    <form @submit.prevent="submit">
      <label>Email <input v-model="form.email" type="email" name="email" autocomplete="username"></label>
      <p v-if="form.errors.email" class="error" data-field="email">{{ form.errors.email }}</p>
      <label>Password <input v-model="form.password" type="password" name="password" autocomplete="current-password"></label>
      <p v-if="form.errors.password" class="error" data-field="password">{{ form.errors.password }}</p>
      <button type="submit" :disabled="form.processing">Sign in</button>
    </form>
    <p class="hint">The sample password is <code>{{ props.demoPassword }}</code>.</p>
  </AppLayout>
</template>
