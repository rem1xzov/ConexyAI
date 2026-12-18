import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { runInNewContext } from 'node:vm';
import ts from 'typescript';

// Run the real PhoneAgent start/signed-in bridge; replace the native, clock and HTTP boundaries.
const source = readFileSync(new URL('../src/services/phoneAgent.ts', import.meta.url), 'utf8');
const compiled = ts.transpileModule(source, {
  compilerOptions: { module: ts.ModuleKind.CommonJS, target: ts.ScriptTarget.ES2020, esModuleInterop: true },
}).outputText;
const flush = () => new Promise(resolve => setImmediate(resolve));
const phoneTool = {};
runInNewContext(ts.transpileModule(
  readFileSync(new URL('../src/utils/phoneTool.ts', import.meta.url), 'utf8'),
  { compilerOptions: { module: ts.ModuleKind.CommonJS, target: ts.ScriptTarget.ES2020 } },
).outputText, { exports: phoneTool, setTimeout, clearTimeout });

function phone(options = {}) {
  const api = {}, nativeEvents = {}, pageEvents = {}, app = {};
  const timer = new Map(), posts = [], removals = [], logs = [];
  let reads = 0, now = 1_000, timerId = 0;
  const navigator = { onLine: !options.offline };
  const doc = { visibilityState: 'visible', addEventListener: (event, f) => { pageEvents[event] = f; } };
  const native = {
    addListener(event, callback) { nativeEvents[event] = callback; },
    setAuth: async () => {},
    getPushToken() { reads++; return (options.read || (() => Promise.resolve({ token: 'fcm-a' })))(reads); },
    getLaunchNotification: async () => options.launch ?? {},
    info: async () => ({ widgetProtocol: options.widgetProtocol, model: 'private-test-label' }),
    execute: async ({ tool }) => { app.nativeCalls.push(tool); return { output: 'preview closed', isError: false }; },
    setEnabled: async ({enabled}) => { app.nativeEnabled = enabled; },
    requestPermission: async ({permission}) => { app.asks.push(permission); return {state:'granted'}; },
    permissions: async () => ({ permissions: { notifications: 'granted' } }),
  };
  const http = {
    async post(path, body, session) {
      posts.push({ path, token: body.token, platform: body.platform, userId: session.expectedUserId });
      await options.post?.(posts.length);
    },
    async delete(path, session) {
      removals.push({ path, token: session.data.token, userId: session.expectedUserId });
    },
  };
  Object.assign(app, { nativeCalls: [], hubCalls: [], asks: [], doc });
  const signalrService = {
    connectionId: 'fixture', isConnected: !!options.connected,
    onPhoneTool(fn) { app.tool = fn; }, onPhoneToolCancel() {}, onStateChange() {},
    onConnected(callback) { app.hubConnected = callback; },
    async invokeIfConnected(...args) { app.hubCalls.push(args); if (args[0]==='foreground') await options.foreground?.(); return true; },
  };
  runInNewContext(compiled, {
    exports: api,
    window: {
      addEventListener(event, f) { pageEvents[event] = f; },
      setTimeout(f, delay) { const id = ++timerId; timer.set(id, { f, delay }); return id; },
      clearTimeout(id) { timer.delete(id); },
    },
    Date: { now: () => now },
    navigator,
    document: doc,
    console: { warn: (...args) => logs.push(args) },
    localStorage: { getItem: () => options.disabled ? '0' : null, setItem() {} },
    require(id) {
      if (id === 'react') return {};
      if (id === '../api/client') return { __esModule: true, default: http };
      if (id === '../utils/authToken') return { userIdFromToken: t => t?.split(':')[0] ?? null };
      if (id === '../utils/mobile') return {
        getNativePlugin: () => native,
        listenForAppState: async onChange => { app.active = onChange; },
      };
      if (id === '../utils/phoneTool') return phoneTool;
      if (id === '../types/hubProtocol') return { HubMethods: { RegisterPhone:'register', SetPhoneForeground:'foreground', PhoneToolResult:'result' } };
      if (id === './signalrService') return { signalrService };
      throw new Error('Unexpected module: ' + id);
    },
  });
  api.startPhoneAgent();
  return {
    api, nativeEvents, app, pageEvents, navigator, posts, removals, logs,
    reads: () => reads,
    timers: () => [...timer.values()].map(({ delay }) => delay),
    advance(ms) { now += ms; },
    async retry() {
      const first = timer.entries().next().value;
      assert(first, 'retry scheduled');
      const [id, { f, delay }] = first;
      timer.delete(id);
      now += delay;
      f();
      await flush();
    },
  };
}

test('FCM failure and failed POST recover independently of the phone-agent switch', async () => {
  const f = phone({
    disabled: true,
    read: async count => ({ token: count === 1 ? null : 'fcm-a' }),
    post: async count => { if (count === 1) throw Error('private data must not be logged'); },
  });
  await flush();
  assert.equal(f.reads(), 0, 'do not look up a token on screen before login');
  f.api.setPhoneAuth('admin:jwt');
  await flush();
  assert.deepEqual(f.timers(), [2_000]);
  await f.retry();
  assert.equal(f.posts.length, 1);
  assert.deepEqual(f.timers(), [8_000]);
  await f.retry();
  assert.deepEqual(f.posts, [
    { path: '/mobile/push-token', token: 'fcm-a', platform: 'android', userId: 'admin' },
    { path: '/mobile/push-token', token: 'fcm-a', platform: 'android', userId: 'admin' },
  ]);
  assert.equal(f.reads(), 2);
  assert.deepEqual(f.timers(), []);
  assert.deepEqual(f.logs, []);
  f.app.active(true);
  f.pageEvents.visibilitychange();
  f.app.hubConnected();
  await flush();
  assert.equal(f.posts.length, 2, 'normal resume and hub churn cause no repeated POST');
  f.advance(24 * 60 * 60 * 1000);
  f.app.active(true);
  await flush();
  assert.equal(f.posts.length, 3, 'a long-running session refreshes even the same token');
});

test('missing Firebase setup does not spin, leaving network/foreground to repair it', async () => {
  const f = phone({ offline: true, read: async () => ({ token: null }) });
  f.api.setPhoneAuth('admin:jwt');
  await flush();
  assert.equal(f.reads(), 0);
  f.navigator.onLine = true;
  f.pageEvents.online();
  await flush();
  await f.retry();
  await f.retry();
  await f.retry();
  assert.equal(f.reads(), 4);
  assert.equal(f.posts.length, 0);
  assert.deepEqual(f.timers(), [], 'bounded foreground retry');
  assert.equal(f.logs.length, 1);
  f.app.active(false);
  f.app.hubConnected();
  await flush();
  assert.equal(f.reads(), 4);
  f.app.active(true);
  await flush();
  assert.equal(f.reads(), 5);
});

test('a later token event wins over a stale in-flight native lookup', async () => {
  let finishLookup;
  const f = phone({ read: () => new Promise(resolve => { finishLookup = resolve; }) });
  f.api.setPhoneAuth('admin:jwt');
  await flush();
  f.nativeEvents.pushToken({ token: 'fcm-new' });
  finishLookup({ token: 'fcm-old' });
  await flush();
  assert.deepEqual(f.posts.map(p => p.token), ['fcm-new']);
});

test('account switch waits for the earlier write and binds each POST/DELETE to the right account', async () => {
  let finishFirstPost;
  const f = phone({ post: count => count === 1 ? new Promise(resolve => { finishFirstPost = resolve; }) : undefined });
  f.api.setPhoneAuth('admin:jwt');
  await flush();
  f.api.setPhoneAuth('customer:jwt');
  await flush();
  assert.deepEqual(f.posts.map(p => p.userId), ['admin']);
  finishFirstPost();
  await flush();
  assert.deepEqual(f.posts.map(p => p.userId), ['admin', 'customer']);
  await f.api.phoneAgentSignOut('customer:jwt');
  assert.deepEqual(f.removals, [{ path: '/mobile/push-token', token: 'fcm-a', userId: 'customer' }]);
  f.app.active(true);
  await flush();
  assert.equal(f.posts.length, 2, 'cannot register again after logout');
});

test('logout is not blocked by a native token lookup that can no longer write', async () => {
  let finishLookup;
  const f = phone({ read: () => new Promise(resolve => { finishLookup = resolve; }) });
  f.api.setPhoneAuth('admin:jwt');
  await flush();
  await f.api.phoneAgentSignOut('admin:jwt');
  finishLookup({ token: 'fcm-a' });
  await flush();
  assert.deepEqual(f.posts, []);
  assert.deepEqual(f.timers(), []);
});

test('native payment notification still routes at cold launch and while open', async () => {
  const f = phone({ launch: { type: 'admin_payment', taskId: 'paid-1' } });
  await flush();
  const tap = [];
  f.api.setPhoneNotificationHandler(target => tap.push(target));
  f.nativeEvents.notificationOpened({ type: 'admin_payment', taskId: 'paid-2' });
  assert.deepEqual(tap, [
    { type: 'admin_payment', taskId: 'paid-1' },
    { type: 'admin_payment', taskId: 'paid-2' },
  ]);
});


test('widget bridge exposes one foreground preview, no device metadata or permission enumeration', async () => {
  const f = phone({ connected:true, widgetProtocol:1 });
  f.api.setPhoneAuth('owner:jwt');
  await f.api.registerPhone();
  assert.equal(f.api.shouldUsePhone('ConexyV1-pro'), true);
  assert.equal(f.api.shouldUsePhone('conexy-cowork'), false);
  assert.equal(f.app.nativeEnabled, true);
  const capabilities = f.app.hubCalls.filter(x => x[0] === 'register').map(x => x[1]);
  assert(capabilities.includes('{"widgetProtocol":1}'));
  assert(capabilities.every(x => x === '{}' || x === '{"widgetProtocol":1}'));
  const invoke = async (id, tool) => {
    f.app.tool({ callId:id,tool,arguments:{title:'Demo',body:'Only plain text'} });
    await flush();
    return f.app.hubCalls.find(x => x[0] === 'result' && x[1] === id)?.[3];
  };
  assert.equal(await invoke('a','phone_widget_preview'), false);
  for (const name of ['phone_widget_photo','phone_request_permission','phone_file_read','phone_screenshot','phone_tap','new-tool']) {
    assert.equal(await invoke(name,name), true);
  }
  f.app.doc.visibilityState = 'hidden';
  assert.equal(await invoke('hidden','phone_widget_preview'), true);
  f.app.doc.visibilityState = 'visible';
  f.api.setPhoneAgentEnabled(false);
  await f.api.registerPhone();
  assert.equal(f.app.nativeEnabled,false);
  assert.equal(f.api.shouldUsePhone('ConexyV1-pro'),false);
  assert.equal(f.app.hubCalls.filter(x=>x[0]==='register').at(-1)[1],'{}');
  assert.equal(await invoke('off','phone_widget_preview'), true);
  assert.deepEqual(f.app.nativeCalls, ['phone_widget_preview']);
  assert.equal(await f.api.requestPhonePermission('accessibility'),'unavailable');
  assert.deepEqual(f.app.asks,[]);
  assert.equal(await f.api.requestPhonePermission('notifications'),'granted');
  assert.deepEqual(f.app.asks,['notifications']);
});

test('legacy native plugin still receives FCM but cannot opt into widget or device control', async () => {
  const f = phone({ connected:true });
  f.api.setPhoneAuth('owner:jwt');
  await f.api.registerPhone(); await flush();
  assert.equal(f.api.shouldUsePhone('ConexyV1-pro'),false);
  assert.equal(f.app.nativeEnabled,false);
  assert.equal(f.posts.length,1);
  assert(f.app.hubCalls.filter(x=>x[0]==='register').every(x=>x[1]==='{}'));
  f.app.tool({ callId:'legacy',tool:'phone_widget_preview' });
  await flush();
  assert.deepEqual(f.app.nativeCalls, []);
  assert.equal(f.app.hubCalls.find(x=>x[1]==='legacy')?.[3], true);
});

test('widget handoff waits for foreground acknowledgement on the current hub', async () => {
  let ack;
  const f = phone({connected:true,widgetProtocol:1,foreground:()=>new Promise(resolve=>{ack=resolve;})});
  f.api.setPhoneAuth('owner:jwt');
  await flush();
  assert.equal(typeof ack,'function');
  assert.equal(f.api.shouldUsePhone('ConexyV1-pro'),false);
  f.app.tool({callId:'early',tool:'phone_widget_preview'});
  await flush();
  assert.deepEqual(f.app.nativeCalls,[]);
  ack(); await flush();
  assert.equal(f.api.shouldUsePhone('ConexyV1-pro'),true);
});
