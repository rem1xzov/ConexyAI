import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { runInNewContext } from 'node:vm';
import ts from 'typescript';

const source = readFileSync(new URL('../src/utils/attachmentDraftPreview.ts', import.meta.url), 'utf8');
const { outputText } = ts.transpileModule(source, { compilerOptions: { module: ts.ModuleKind.CommonJS } });
const api = {};
runInNewContext(outputText, { exports: api });

test('an outgoing attachment can reuse its own local preview without adding fields to the API DTO', () => {
  const attachment = { fileName: 'photo.png', contentType: 'image/png', contentBase64: 'AA==' };
  const expected = JSON.stringify(attachment);
  api.rememberDraftAttachmentPreview(attachment, 'blob:local-photo');
  assert.equal(api.draftAttachmentPreview(attachment), 'blob:local-photo');
  assert.equal(api.draftAttachmentPreview({ ...attachment }), undefined);
  assert.equal(JSON.stringify(attachment), expected);
});

test('preview bridge accepts only a local image URL, not a document or external URL', () => {
  const document = { fileName: 'notes.pdf', contentType: 'application/pdf', contentBase64: 'AA==' };
  const image = { fileName: 'photo.png', contentType: 'image/png', contentBase64: 'AA==' };
  api.rememberDraftAttachmentPreview(document, 'blob:local-document');
  api.rememberDraftAttachmentPreview(image, 'https://example.invalid/photo.png');
  assert.equal(api.draftAttachmentPreview(document), undefined);
  assert.equal(api.draftAttachmentPreview(image), undefined);
});
