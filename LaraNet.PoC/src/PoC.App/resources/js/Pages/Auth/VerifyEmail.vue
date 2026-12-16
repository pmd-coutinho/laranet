<script setup lang="ts">
import { Link, useForm } from '@inertiajs/vue3'
import AppLayout from '../../Layouts/AppLayout.vue'
import { trans } from '../../i18n'

// M17 phase 2: Breeze's VerifyEmail page (verification.notice).
const form = useForm({})

function resend() {
  form.post('/inertia/email/verification-notification')
}
</script>

<template>
  <AppLayout :title="trans('messages.account.verify.title')">
    <p>{{ trans('messages.account.verify.intro') }}</p>
    <form class="inline" @submit.prevent="resend">
      <button type="submit" :disabled="form.processing">{{ trans('messages.account.verify.resend') }}</button>
    </form>
    <Link href="/inertia/logout" method="post" as="button" class="inline">{{ trans('messages.nav.sign_out') }}</Link>
  </AppLayout>
</template>
