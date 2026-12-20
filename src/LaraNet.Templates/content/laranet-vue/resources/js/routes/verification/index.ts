import { defineRoute } from '@/wayfinder';

export const notice = defineRoute('/email/verify', 'get');
export const send = defineRoute('/email/verification-notification', 'post');
