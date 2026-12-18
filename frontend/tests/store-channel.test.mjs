import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { runInNewContext } from 'node:vm';
import ts from 'typescript';

const compiled = ts.transpileModule(readFileSync(new URL('../src/utils/mobile.ts', import.meta.url), 'utf8'),
  { compilerOptions: { module: ts.ModuleKind.CommonJS, target: ts.ScriptTarget.ES2020 } }).outputText;

test('Play consumption mode is a native Android distribution channel, not a browser UA or query', () => {
  const check=(platform,userAgent) => {
    const window = { Capacitor: { isNativePlatform:()=>platform!=='web', getPlatform:()=>platform }, navigator:{userAgent} };
    const api={}; runInNewContext(compiled, { exports:api,window });
    return api.isPlayConsumptionOnly();
  };
  assert(check('android','Agent ConexyPlayStore/1'));
  for(const [p,ua] of [['android','Agent'],['android','XConexyPlayStore/1'],['android','ConexyPlayStore/11'],['ios','ConexyPlayStore/1'],['web','Agent ConexyPlayStore/1']]) assert.equal(check(p,ua),false);
});
