import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { runInNewContext } from 'node:vm';
import ts from 'typescript';

const source = readFileSync(new URL('../src/utils/taxReceipt.ts', import.meta.url), 'utf8');
const compiled = ts.transpileModule(source, {
  compilerOptions: { module: ts.ModuleKind.CommonJS, target: ts.ScriptTarget.ES2020 },
}).outputText;
const api = {};
runInNewContext(compiled, { exports: api });

test('only canonical official print receipt links are rendered or accepted by the UI', () => {
  const link = 'https://lknpd.nalog.ru/api/v1/receipt/000000000000/abc123_def-4/print';
  assert.equal(api.officialReceiptUrl(' HTTPS://LKNPD.NALOG.RU' + link.slice(22) + '/ '), link);
  for (const candidate of [
    '',
    null,
    'http://' + link.slice(8),
    link.replace('lknpd.nalog.ru', 'example.test'),
    link.replace('lknpd.nalog.ru', 'lknpd.nalog.ru.example.test'),
    link.replace('lknpd.nalog.ru', 'lknpd.nalog.ru:443'),
    link + '?extra=value',
    link + '#page',
    link.replace('/print', '/json'),
  ]) {
    assert.equal(api.officialReceiptUrl(candidate), null);
  }
});
