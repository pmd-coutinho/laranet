import { defineRoute } from '@/wayfinder';

export const request = defineRoute('/forgot-password', 'get');
export const email = defineRoute('/forgot-password', 'post');
export const update = defineRoute('/reset-password', 'post');
export const confirm = defineRoute('/user/confirm-password', 'get');
