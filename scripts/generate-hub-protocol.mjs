#!/usr/bin/env node
// ============================================================================
// SignalR hub protocol generator (no npm dependencies; needs only Node.js).
//
//   node scripts/generate-hub-protocol.mjs          # rewrite the generated files
//   node scripts/generate-hub-protocol.mjs --check  # verify they are up to date (CI)
//
// Source of truth: protocol/hub-events.json (hub event names, hub method names,
// directions, payload types and the task_ scope-id convention).
//
// Outputs:
//   ConexyAI.Shared/Protocol/HubEvents.cs          (C# constants for server + desktop)
//   frontend/src/types/hubProtocol.ts              (TypeScript constants + payload map)
//
// Do not edit the generated files by hand: change the manifest, run this script and
// commit both the manifest and its output. HubProtocolContractTests (ConexyAI.Tests)
// fails if the generated constants or any C#/TS call site drift from the manifest.
// ============================================================================
import fs from 'node:fs';
import path from 'node:path';
import os from 'node:os';
import { fileURLToPath } from 'node:url';

const scriptDir = path.dirname(fileURLToPath(import.meta.url));
const rootDir = path.resolve(scriptDir, '..');
const manifestPath = path.join(rootDir, 'protocol', 'hub-events.json');

const CSHARP_PATH = 'ConexyAI.Shared/Protocol/HubEvents.cs';
const TYPESCRIPT_PATH = 'frontend/src/types/hubProtocol.ts';
const EOL = os.EOL;

const DIRECTIONS = new Set(['server-to-client', 'client-to-server']);
const KINDS = new Set(['event', 'hub-method']);
const IDENTIFIER = /^[A-Za-z_][A-Za-z0-9_]*$/;
const TS_TYPE = /^[A-Za-z_$][A-Za-z0-9_$]*$/;
const TS_PRIMITIVES = new Set(['string', 'number', 'boolean', 'unknown', 'void', 'null']);

function fail(message) {
  console.error(`hub-protocol: ${message}`);
  process.exit(1);
}

function readManifest() {
  if (!fs.existsSync(manifestPath)) fail(`manifest not found: ${manifestPath}`);
  let manifest;
  try {
    manifest = JSON.parse(fs.readFileSync(manifestPath, 'utf8'));
  } catch (error) {
    fail(`invalid JSON in protocol/hub-events.json: ${error.message}`);
  }
  return manifest;
}

function validate(manifest) {
  if (manifest.version !== 1) fail('manifest.version must be 1');
  if (typeof manifest.hubPath !== 'string' || !manifest.hubPath.startsWith('/')) {
    fail('manifest.hubPath must be an absolute route such as "/hubs/conexy"');
  }
  if (!Array.isArray(manifest.entries) || manifest.entries.length === 0) {
    fail('manifest.entries must be a non-empty array');
  }

  const seen = new Map();
  for (const entry of manifest.entries) {
    const where = `entries[${entry?.name ?? '?'}]`;
    if (!entry || typeof entry !== 'object') fail(`${where}: entry must be an object`);
    if (typeof entry.name !== 'string' || !IDENTIFIER.test(entry.name)) {
      fail(`${where}: name must be an identifier (got ${JSON.stringify(entry.name)})`);
    }
    if (seen.has(entry.name)) fail(`${where}: duplicate name "${entry.name}"`);
    seen.set(entry.name, entry);
    if (!DIRECTIONS.has(entry.direction)) fail(`${where}: unknown direction "${entry.direction}"`);
    if (!KINDS.has(entry.kind)) fail(`${where}: unknown kind "${entry.kind}"`);
    if (entry.kind === 'event' && entry.direction !== 'server-to-client') {
      fail(`${where}: a broadcast event must be server-to-client`);
    }
    if (entry.kind === 'hub-method' && entry.direction !== 'client-to-server') {
      fail(`${where}: a hub method must be client-to-server`);
    }
    if (!Array.isArray(entry.clients) || entry.clients.length === 0) {
      fail(`${where}: clients must be a non-empty array (web/desktop/phone)`);
    }

    if (entry.kind === 'event') {
      if (typeof entry.scopeId !== 'boolean') fail(`${where}: events need a boolean scopeId`);
      if (!entry.payload || typeof entry.payload !== 'object') fail(`${where}: events need a payload object`);
      if (typeof entry.payload.csharp !== 'string' || entry.payload.csharp.length === 0) {
        fail(`${where}: payload.csharp is required`);
      }
      if (typeof entry.payload.typescript !== 'string' || !TS_TYPE.test(entry.payload.typescript)) {
        fail(`${where}: payload.typescript must be a TypeScript type identifier`);
      }
    } else {
      if (!Array.isArray(entry.args) || !entry.args.every((arg) => typeof arg === 'string' && arg.length > 0)) {
        fail(`${where}: hub methods need an args array of C# parameter declarations`);
      }
      if (typeof entry.returns !== 'string' || entry.returns.length === 0) {
        fail(`${where}: hub methods need a returns type`);
      }
    }
  }

  return manifest;
}

function sortedEntries(manifest, kind) {
  return manifest.entries
    .filter((entry) => entry.kind === kind)
    .slice()
    .sort((a, b) => a.name.localeCompare(b.name, 'en'));
}

function xmlEscape(text) {
  return String(text).replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;');
}

function generatedHeader() {
  return [
    '// <auto-generated>',
    '//   Generated by scripts/generate-hub-protocol.mjs from protocol/hub-events.json.',
    '//   Do not edit manually: update the manifest and run the generator.',
    '// </auto-generated>',
    '',
  ].join('\n');
}

function generateCsharp(manifest) {
  const events = sortedEntries(manifest, 'event');
  const methods = sortedEntries(manifest, 'hub-method');
  const lines = [];

  lines.push(generatedHeader().trimEnd(), '');
  lines.push('namespace ConexyAI.Shared.Protocol;', '');
  lines.push('/// <summary>');
  lines.push('/// SignalR hub route and wire names for the ConexyAI hub. Generated from');
  lines.push('/// <c>protocol/hub-events.json</c>; both the server and the desktop client use these');
  lines.push('/// constants instead of string literals so a rename cannot compile on one side only.');
  lines.push('/// </summary>');
  lines.push('public static class HubProtocol', '{');
  lines.push('    /// <summary>The SignalR route mapped by <c>Program.cs</c>.</summary>');
  lines.push(`    public const string Path = "${manifest.hubPath}";`);
  lines.push('}', '');

  lines.push('/// <summary>Broadcast event names (server &#8594; client).</summary>');
  lines.push('public static class HubEvents', '{');
  for (const entry of events) {
    const clients = entry.clients.join(', ');
    const scope = entry.scopeId ? 'yes' : 'no';
    lines.push(
      `    /// <summary>server-to-client event; payload: ${xmlEscape(entry.payload.csharp)}; clients: ${xmlEscape(clients)}; scopeId: ${scope}.</summary>`,
    );
    lines.push(`    public const string ${entry.name} = "${entry.name}";`);
  }
  lines.push('}', '');

  lines.push('/// <summary>Hub method names (client &#8594; server, invokable).</summary>');
  lines.push('public static class HubMethods', '{');
  for (const entry of methods) {
    const args = entry.args.length > 0 ? entry.args.join(', ') : 'none';
    lines.push(
      `    /// <summary>client-to-server hub method; args: ${xmlEscape(args)}; returns: ${xmlEscape(entry.returns)}; clients: ${xmlEscape(entry.clients.join(', '))}.</summary>`,
    );
    lines.push(`    public const string ${entry.name} = "${entry.name}";`);
  }
  lines.push('}');

  return `${lines.join('\n').replace(/\n{3,}/g, '\n\n')}\n`;
}

function generateTypescript(manifest) {
  const events = sortedEntries(manifest, 'event');
  const methods = sortedEntries(manifest, 'hub-method');
  const importedTypes = [
    ...new Set(
      events
        .map((entry) => entry.payload.typescript)
        .filter((type) => !TS_PRIMITIVES.has(type)),
    ),
  ].sort((a, b) => a.localeCompare(b, 'en'));

  const lines = [];
  lines.push(generatedHeader().trimEnd(), '');
  if (importedTypes.length > 0) {
    lines.push(`import type { ${importedTypes.join(', ')} } from './signalr';`, '');
  }

  lines.push('/** SignalR hub route the frontend connects to (mapped by the server in Program.cs). */');
  lines.push(`export const HUB_PATH = '${manifest.hubPath}';`, '');

  lines.push('/** Broadcast event names (server \u2192 client). */');
  lines.push('export const HubEvents = {');
  for (const entry of events) lines.push(`  ${entry.name}: '${entry.name}',`);
  lines.push('} as const;', '');

  lines.push('/** Hub method names (client \u2192 server, invokable). */');
  lines.push('export const HubMethods = {');
  for (const entry of methods) lines.push(`  ${entry.name}: '${entry.name}',`);
  lines.push('} as const;', '');

  lines.push('export type HubEventName = (typeof HubEvents)[keyof typeof HubEvents];');
  lines.push('export type HubMethodName = (typeof HubMethods)[keyof typeof HubMethods];', '');

  lines.push('/**');
  lines.push(' * Wire payload of every broadcast event, mapped to the interfaces that already exist in');
  lines.push(' * `types/signalr.ts`. Events consumed only by the desktop/phone clients map to');
  lines.push(' * `unknown` here on purpose: their types live in the corresponding client.');
  lines.push(' */');
  lines.push('export interface HubEventPayloads {');
  for (const entry of events) lines.push(`  ${entry.name}: ${entry.payload.typescript};`);
  lines.push('}');

  return `${lines.join('\n').replace(/\n{3,}/g, '\n\n')}\n`;
}

function writeGenerated(relativePath, content, checkOnly) {
  const target = path.join(rootDir, relativePath);
  const native = content.replace(/\n/g, EOL);
  const current = fs.existsSync(target)
    ? fs.readFileSync(target, 'utf8').replace(/\r\n/g, '\n')
    : null;

  if (checkOnly) {
    if (current !== content) {
      fail(`${relativePath} is out of date; run: node scripts/generate-hub-protocol.mjs`);
    }
    return false;
  }

  if (current !== content) {
    fs.mkdirSync(path.dirname(target), { recursive: true });
    fs.writeFileSync(target, native, 'utf8');
    return true;
  }
  return false;
}

function main() {
  const checkOnly = process.argv.includes('--check');
  const manifest = validate(readManifest());
  const csharp = generateCsharp(manifest);
  const typescript = generateTypescript(manifest);

  const changedCs = writeGenerated(CSHARP_PATH, csharp, checkOnly);
  const changedTs = writeGenerated(TYPESCRIPT_PATH, typescript, checkOnly);

  const events = manifest.entries.filter((entry) => entry.kind === 'event').length;
  const methods = manifest.entries.filter((entry) => entry.kind === 'hub-method').length;
  const verb = checkOnly ? 'up to date' : changedCs || changedTs ? 'updated' : 'unchanged';
  console.log(
    `hub-protocol: ${events} event(s) + ${methods} hub method(s) from protocol/hub-events.json — ${verb}`,
  );
}

main();
