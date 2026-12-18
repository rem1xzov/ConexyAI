import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { runInNewContext } from 'node:vm';
import ts from 'typescript';

// Run the real API module, exchanging only the browser store, session and HTTP boundary for fixtures.
// No merchant, external credentials, browser download or additional package is needed.
const source = readFileSync(new URL('../src/api/paymentsApi.ts', import.meta.url), 'utf8');
const compiled = ts.transpileModule(source, {
  compilerOptions: { module: ts.ModuleKind.CommonJS, target: ts.ScriptTarget.ES2020, esModuleInterop: true },
}).outputText;
const owner = 'aaaa', first = '11111111-1111-4111-8111-111111111111', next = '22222222-2222-4222-8222-222222222222';
const key = 'conexy:checkout:aaaa:max';

function page(storage, http, getOwner = () => owner) {
  const api = {};
  runInNewContext(compiled, { exports: api, window: { localStorage: storage }, require: id => {
    if (id === 'axios') return { isAxiosError: e => !!e?.response };
    if (id === './client') return { __esModule: true, default: http, getAuthToken: getOwner };
    if (id === '../utils/authToken') return { userIdFromToken: t => t };
    throw new Error('Unexpected module: ' + id);
  } });
  return api;
}

function saved() {
  const map = new Map();
  return { getItem: k => map.get(k) ?? null, setItem: (k, v) => map.set(k, v), removeItem: k => map.delete(k) };
}

test('lost reply, pending redirect, fast webhook and reload never create another invoice before the matching receipt', async () => {
  const store = saved();
  let reservations = 0, posts = 0, settled = false;
  const http = { post: async (path, body) => {
    if (path === '/payments/reserve') return { data: { paymentId: ++reservations === 1 ? first : next } };
    assert.equal(body.paymentId, store.getItem(key), 'local pointer must already be durable');
    if (++posts === 1) throw Error('lost response');
    return { data: { paymentId: body.paymentId, planId: 'Max', status: settled ? 'succeeded' : 'pending' } };
  } };
  const initial = page(store, http);
  await Promise.all([assert.rejects(initial.createPayment('Max')), assert.rejects(initial.createPayment('ProMax'))]);
  assert.equal(posts, 1);
  const retry = page(store, http);
  assert.equal((await retry.createPayment('Max')).status, 'pending');
  assert.equal(store.getItem(key), first);
  settled = true;
  const restored = page(store, http);
  assert.equal((await restored.createPayment('Max')).paymentId, first);
  assert.equal(store.getItem(key), first, 'even a terminal HTTP start reply is not a displayed receipt');
  assert.equal(reservations, 1);
  restored.sawTerminalCheckout({ planId: 'Max', paymentId: first, status: 'pending' });
  restored.sawTerminalCheckout({ planId: 'Max', paymentId: next, status: 'succeeded' });
  page(store, http, () => 'bbbb').sawTerminalCheckout({ planId: 'Max', paymentId: first, status: 'succeeded' });
  assert.equal(store.getItem(key), first);
  restored.sawTerminalCheckout({ planId: 'Max', paymentId: first, status: 'succeeded' });
  assert.equal(store.getItem(key), null);
  assert.equal((await restored.createPayment('Max')).paymentId, next);
  assert.equal(reservations, 2, 'new deliberate purchase starts only after the actual matching receipt');
});

test('missing server order, failed persistence and malformed reservation never start a replacement', async () => {
  const store = saved();
  store.setItem(key, first);
  let count = 0;
  const http = { post: async (p) => {
    assert.equal(p, '/payments'); count++;
    throw Object.assign(new Error('missing'), { response: { status: 404 } });
  }};
  const api = page(store, http);
  await assert.rejects(api.createPayment('Max'), e => e instanceof api.CheckoutReferenceError && e.paymentId === first);
  assert.equal(count, 1);
  assert.equal(store.getItem(key), first);
  const failed = page({ getItem: () => null, setItem: () => { throw Error('disabled'); } }, {
    post: async p => { assert.equal(p, '/payments/reserve'); return { data: { paymentId: first } }; },
  });
  await assert.rejects(failed.createPayment('Max'), e => e instanceof failed.CheckoutStorageError);
  const broken = page(saved(), { post: async p => { assert.equal(p, '/payments/reserve'); return { data: {} }; } });
  await assert.rejects(broken.createPayment('Max'), /reservation is unavailable/);
});
