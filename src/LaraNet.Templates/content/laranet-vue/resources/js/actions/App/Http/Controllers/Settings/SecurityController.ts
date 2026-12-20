import { defineRoute } from '@/wayfinder';

export const edit = defineRoute('/settings/security', 'get');
export const update = defineRoute('/settings/password', 'put');

const SecurityController = { edit, update };

export default SecurityController;
