<script setup lang="ts">
import { Link } from '@inertiajs/vue3'
import AppLayout from '../Layouts/AppLayout.vue'
import { trans } from '../i18n'

// M17 phase 2: Breeze's Dashboard, behind auth and verified.
</script>

<template>
  <AppLayout :title="trans('messages.account.dashboard.title')">
    <p class="dashboard">{{ trans('messages.account.dashboard.body') }}</p>
    <p><Link href="/inertia/profile">{{ trans('messages.nav.profile') }}</Link></p>
  </AppLayout>
</template>
