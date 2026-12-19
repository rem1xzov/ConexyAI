import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { createRequire } from 'node:module';
import { runInNewContext } from 'node:vm';
import ts from 'typescript';
import { createElement } from 'react';
import { renderToStaticMarkup } from 'react-dom/server';

const require = createRequire(import.meta.url);
const source = readFileSync(new URL('../src/components/ComputerView.tsx', import.meta.url), 'utf8');
const compiled = ts.transpileModule(source, {
  compilerOptions: { module: ts.ModuleKind.CommonJS, target: ts.ScriptTarget.ES2020, jsx: ts.JsxEmit.ReactJSX },
}).outputText;
const api = {};
runInNewContext(compiled, {
  exports: api,
  require: name => name === './ComputerLive' || name.endsWith('.css') ? {} : name === 'react-i18next'
    ? { useTranslation: () => ({ i18n: { language: 'en' } }) } : require(name),
});
const render = (props = {}) => renderToStaticMarkup(createElement(api.ComputerView, {
  steps: [{ name: 'computer_type', status: 'running', command: 'secret-input' }],
  frames: [], live: true, stopped: false, onStop() {}, ...props,
}));

test('Computer view separates desktop and browser tools from unrelated events', () => {
  for (const name of ['computer_click','screen_capture','window_focus','browser_open','take_screenshot'])
    assert.ok(api.isComputerStep({type:'tool', name}));
  for (const name of ['phone_screenshot','bash','read_file'])
    assert.ok(!api.isComputerStep({type:'tool', name}));
});
test('Computer view shows activity before the first frame and keeps typed text out', () => {
  const html = render();
  assert.match(html, /No screenshots received/);
  assert.match(html, /Running/);
  assert.match(html, /Stop/);
  assert.doesNotMatch(html, /secret-input|<img/);
});
test('Stopped turns show the last frame without a running state or stop control', () => {
  const html = render({frames:['first','latest'],live:false,stopped:true});
  assert.match(html, /Stopped/);
  assert.match(html, /base64,latest/);
  assert.doesNotMatch(html, /cv-stop|Running|base64,first/);
});