#!/usr/bin/env node
import { readFileSync, readdirSync, statSync } from 'node:fs';
import { join, relative } from 'node:path';
import { fileURLToPath } from 'node:url';

const root = fileURLToPath(new URL('..', import.meta.url));
const errors = [];
const fail = (file, msg) => errors.push(`${relative(root, file)}: ${msg}`);

const exactVersion = /^\d+\.\d+\.\d+(\.\d+)?(-[0-9A-Za-z.-]+)?$/;
const frameworkBound = /^Microsoft\.(AspNetCore|EntityFrameworkCore|Extensions)\./;

function findFiles(dir, match, out = []) {
  for (const name of readdirSync(dir)) {
    if (['bin', 'obj', 'node_modules', '.git', '.nuxt', '.output'].includes(name)) continue;
    const path = join(dir, name);
    if (statSync(path).isDirectory()) findFiles(path, match, out);
    else if (match(name)) out.push(path);
  }
  return out;
}

const globalJsonPath = join(root, 'global.json');
const sdkVersion = JSON.parse(readFileSync(globalJsonPath, 'utf8')).sdk?.version ?? '';
if (!exactVersion.test(sdkVersion)) fail(globalJsonPath, `sdk.version "${sdkVersion}" is not an exact version`);
const sdkMajor = sdkVersion.split('.')[0];

for (const file of ['backend', 'workers'].flatMap((dir) => findFiles(join(root, dir), (n) => n.endsWith('.csproj')))) {
  const xml = readFileSync(file, 'utf8');
  const tfm = xml.match(/<TargetFramework>net(\d+)\.\d+<\/TargetFramework>/)?.[1];
  if (!tfm) fail(file, 'no single netN.0 TargetFramework');
  else if (tfm !== sdkMajor) fail(file, `targets net${tfm}.0 but global.json pins SDK ${sdkVersion}`);

  for (const [tag] of xml.matchAll(/<PackageReference\b[^>]*>/g)) {
    const name = tag.match(/Include="([^"]+)"/)?.[1] ?? '?';
    const version = tag.match(/Version="([^"]+)"/)?.[1];
    if (!version) fail(file, `${name} has no Version attribute`);
    else if (!exactVersion.test(version)) fail(file, `${name} ${version} is not an exact version`);
    else if (tfm && frameworkBound.test(name) && version.split('.')[0] !== tfm)
      fail(file, `${name} ${version} does not match net${tfm}.0; pin ${tfm}.0.x`);
  }
}

const toolsPath = join(root, 'dotnet-tools.json');
for (const [name, tool] of Object.entries(JSON.parse(readFileSync(toolsPath, 'utf8')).tools ?? {})) {
  if (!exactVersion.test(tool.version ?? '')) fail(toolsPath, `${name} ${tool.version} is not an exact version`);
  else if (name === 'dotnet-ef' && tool.version.split('.')[0] !== sdkMajor)
    fail(toolsPath, `${name} ${tool.version} does not match SDK ${sdkVersion}; pin ${sdkMajor}.0.x`);
}

const pkgPath = join(root, 'frontend', 'package.json');
const pkg = JSON.parse(readFileSync(pkgPath, 'utf8'));
for (const [name, version] of Object.entries(pkg.dependencies ?? {})) {
  if (!exactVersion.test(version)) fail(pkgPath, `dependency ${name} ${version} is not an exact version`);
}
const ts = pkg.dependencies?.typescript ?? pkg.devDependencies?.typescript;
if (!ts?.startsWith('5.')) fail(pkgPath, `typescript ${ts} must stay on 5.x until vue-tsc supports the native compiler`);
if (!/^pnpm@\d+\.\d+\.\d+$/.test(pkg.packageManager ?? '')) fail(pkgPath, 'packageManager must pin an exact pnpm version');

const workflowsDir = join(root, '.github', 'workflows');
for (const file of findFiles(workflowsDir, (n) => /\.ya?ml$/.test(n))) {
  for (const [, action] of readFileSync(file, 'utf8').matchAll(/^\s*-?\s*uses:\s*([^\s#]+)/gm)) {
    if (action.startsWith('./') || action.startsWith('docker://')) continue;
    if (!/@[0-9a-f]{40}$/.test(action)) fail(file, `${action} must be pinned to a full commit SHA`);
  }
}

if (errors.length) {
  console.error(`Package pin check failed:\n${errors.map((e) => `  ${e}`).join('\n')}`);
  process.exit(1);
}
console.log('Package pins OK');
