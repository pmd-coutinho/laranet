import { defineRoute } from '@/wayfinder';

export const edit = defineRoute('/settings/profile', 'get');
export const update = defineRoute('/settings/profile', 'patch');
export const destroy = defineRoute('/settings/profile', 'delete');
