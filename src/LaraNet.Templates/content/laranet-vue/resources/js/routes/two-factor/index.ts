import { defineRoute } from '@/wayfinder';

export const enable = defineRoute('/user/two-factor-authentication', 'post');
export const disable = defineRoute('/user/two-factor-authentication', 'delete');
export const confirm = defineRoute('/user/confirmed-two-factor-authentication', 'post');
export const qrCode = defineRoute('/user/two-factor-qr-code', 'get');
export const secretKey = defineRoute('/user/two-factor-secret-key', 'get');
export const recoveryCodes = defineRoute('/user/two-factor-recovery-codes', 'get');
export const regenerateRecoveryCodes = defineRoute('/user/two-factor-recovery-codes', 'post');
