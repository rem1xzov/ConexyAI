import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { runInNewContext } from 'node:vm';
import ts from 'typescript';

function attachmentStore(globals) {
  const source = readFileSync(new URL('../src/utils/attachmentStore.ts', import.meta.url), 'utf8');
  const compiled = ts.transpileModule(source, { compilerOptions: {
    target: ts.ScriptTarget.ES2022, module: ts.ModuleKind.CommonJS,
  } });
  const api = {};
  runInNewContext(compiled.outputText, { exports: api, console, Blob, Uint8Array, atob, ...globals });
  return api;
}

function indexedFixture() {
  const rows = new Map(), writes = [];
  let reads = 0, opens = 0;
  const db = {
    transaction(_store, mode) {
      const tx = {
        objectStore() { return {
          index() { return { openCursor: () => ({}) }; },
          put(row) {
            assert.equal(mode, 'readwrite');
            const req = {};
            queueMicrotask(() => req.onsuccess?.());
            writes.push({
              commit() { rows.set(row.id, row); tx.oncomplete?.(); },
              abort() { tx.error = Error('write aborted'); tx.onabort?.(); },
            });
            return req;
          },
          get(id) {
            reads++;
            const req = { result: rows.get(id) };
            queueMicrotask(() => req.onsuccess?.());
            return req;
          },
        }; },
      };
      return tx;
    },
  };
  const globals = {
    indexedDB: { open() { opens++; const req = { result: db }; queueMicrotask(() => req.onsuccess()); return req; } },
    IDBKeyRange: { upperBound: () => ({}) },
  };
  return { api: attachmentStore(globals), rows, writes, reads: () => reads, opens: () => opens };
}

test('persisted originals no longer stay in the tab cache after the transaction commits or after viewing', async () => {
  const { api, rows, writes, reads } = indexedFixture();
  const file = new Blob(['saved']);
  const pending = api.saveOriginal('a', file, true);
  await new Promise(resolve => setImmediate(resolve));
  assert.equal(await api.loadOriginal('a'), file, 'original remains available during the write');
  writes[0].commit();
  await pending;
  assert.equal(await api.loadOriginal('a'), file);
  assert.equal(reads(), 1, 'read from persistent storage, not a second copy in the tab');
  rows.delete('a');
  assert.equal(await api.loadOriginal('a'), undefined, 'viewing did not repopulate the unbounded cache');
});

test('if IndexedDB aborts after put success, the in-tab copy is still readable', async () => {
  const { api, writes, reads } = indexedFixture();
  const file = new Blob(['fallback']);
  const pending = api.saveOriginal('b', file, true);
  await new Promise(resolve => setImmediate(resolve));
  writes[0].abort();
  await pending;
  assert.equal(await api.loadOriginal('b'), file);
  assert.equal(reads(), 0);
});

test('incognito originals do not open IndexedDB', async () => {
  const { api, opens } = indexedFixture();
  const file = new Blob(['temporary']);
  await api.saveOriginal('private', file, false);
  assert.equal(await api.loadOriginal('private'), file);
  assert.equal(opens(), 0);
});

test('a late commit cannot evict a newer pending write with the same id', async () => {
  const { api, writes } = indexedFixture();
  const older = new Blob(['one']), latest = new Blob(['two']);
  const first = api.saveOriginal('shared', older, true);
  const second = api.saveOriginal('shared', latest, true);
  await new Promise(resolve => setImmediate(resolve));
  writes[0].commit();
  await first;
  assert.equal(await api.loadOriginal('shared'), latest);
  writes[1].abort();
  await second;
  assert.equal(await api.loadOriginal('shared'), latest);
});

test('if IndexedDB is unavailable, originals can still be opened during this session', async () => {
  const api = attachmentStore({});
  const file = new Blob(['fallback']);
  await api.saveOriginal('offline', file, true);
  assert.equal(await api.loadOriginal('offline'), file);
});
