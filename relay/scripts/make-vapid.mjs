// Prints a new VAPID key pair as ONE line of JSON. Paste it when `wrangler secret put VAPID_JWK` asks. Never commit it.
import { webcrypto as c } from 'node:crypto';
const kp = await c.subtle.generateKey({ name: 'ECDSA', namedCurve: 'P-256' }, true, ['sign', 'verify']);
console.log(JSON.stringify(await c.subtle.exportKey('jwk', kp.privateKey)));
