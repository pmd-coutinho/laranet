<script setup lang="ts">
import { useForm } from '@inertiajs/vue3'
import AppLayout from '../../Layouts/AppLayout.vue'
import { trans } from '../../i18n'
import type { ProfileEditPage } from '../../types/inertia.generated'

// M17 phase 2: Breeze's Profile/Edit page and its three partials: profile information, password, delete account.
const props = defineProps<ProfileEditPage>()

const profile = useForm({ name: props.name, email: props.email })
const password = useForm({ current_password: '', password: '', password_confirmation: '' })
const deletion = useForm({ password: '' })
const resend = useForm({})

function updateProfile() {
  profile.patch('/inertia/profile', { preserveScroll: true })
}

function updatePassword() {
  password.put('/inertia/password', { preserveScroll: true, onFinish: () => password.reset() })
}

function deleteAccount() {
  deletion.delete('/inertia/profile', { preserveScroll: true, onFinish: () => deletion.reset() })
}

function resendVerification() {
  resend.post('/inertia/email/verification-notification', { preserveScroll: true })
}
</script>

<template>
  <AppLayout :title="trans('messages.account.profile.title')">
    <section id="profile-information">
      <h2>{{ trans('messages.account.profile.info') }}</h2>
      <p>{{ trans('messages.account.profile.info_intro') }}</p>
      <form @submit.prevent="updateProfile">
        <label>{{ trans('messages.fields.name') }} <input v-model="profile.name" type="text" name="name" autocomplete="name"></label>
        <p v-if="profile.errors.name" class="error" data-field="name">{{ profile.errors.name }}</p>
        <label>{{ trans('messages.fields.email') }} <input v-model="profile.email" type="email" name="email" autocomplete="username"></label>
        <p v-if="profile.errors.email" class="error" data-field="email">{{ profile.errors.email }}</p>
        <button type="submit" :disabled="profile.processing">{{ trans('messages.account.profile.save') }}</button>
      </form>
      <template v-if="!props.verified">
        <p class="unverified">{{ trans('messages.account.profile.unverified') }}</p>
        <form @submit.prevent="resendVerification">
          <button type="submit" :disabled="resend.processing">{{ trans('messages.account.profile.resend') }}</button>
        </form>
      </template>
    </section>
    <section id="update-password">
      <h2>{{ trans('messages.account.password.title') }}</h2>
      <p>{{ trans('messages.account.password.intro') }}</p>
      <form @submit.prevent="updatePassword">
        <label>{{ trans('messages.fields.current_password') }} <input v-model="password.current_password" type="password" name="current_password" autocomplete="current-password"></label>
        <p v-if="password.errors.current_password" class="error" data-field="current_password">{{ password.errors.current_password }}</p>
        <label>{{ trans('messages.fields.new_password') }} <input v-model="password.password" type="password" name="password" autocomplete="new-password"></label>
        <p v-if="password.errors.password" class="error" data-field="password">{{ password.errors.password }}</p>
        <label>{{ trans('messages.fields.password_confirmation') }} <input v-model="password.password_confirmation" type="password" name="password_confirmation" autocomplete="new-password"></label>
        <button type="submit" :disabled="password.processing">{{ trans('messages.account.password.save') }}</button>
      </form>
    </section>
    <section id="delete-account">
      <h2>{{ trans('messages.account.delete.title') }}</h2>
      <p>{{ trans('messages.account.delete.intro') }}</p>
      <form @submit.prevent="deleteAccount">
        <label>{{ trans('messages.account.delete.confirm') }} <input v-model="deletion.password" type="password" name="password" autocomplete="current-password"></label>
        <p v-if="deletion.errors.password" class="error" data-field="password">{{ deletion.errors.password }}</p>
        <button type="submit" class="danger" :disabled="deletion.processing">{{ trans('messages.account.delete.submit') }}</button>
      </form>
    </section>
  </AppLayout>
</template>
