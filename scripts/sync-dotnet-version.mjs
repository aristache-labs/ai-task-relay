import { readFile, writeFile } from 'node:fs/promises';

const root = new URL('../', import.meta.url);
const manifest = JSON.parse(await readFile(new URL('package.json', root), 'utf8'));
const match = /^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)(?:-([0-9A-Za-z.-]+))?(?:\+([0-9A-Za-z.-]+))?$/.exec(manifest.version);
if (!match || match.slice(1, 4).some(value => Number(value) > 65534)) {
  throw new Error('Package version cannot be represented as a .NET assembly version.');
}

const lockPath = new URL('package-lock.json', root);
const lock = JSON.parse(await readFile(lockPath, 'utf8'));
if (!lock.packages?.[''] || lock.name !== manifest.name) {
  throw new Error('Expected the npm lockfile for this root package.');
}
lock.version = manifest.version;
lock.packages[''].version = manifest.version;

const assemblyVersion = `${match[1]}.${match[2]}.${match[3]}.0`;
const props = `<!-- Generated from package.json by npm run version:sync. -->
<Project>
  <PropertyGroup>
    <Version>${manifest.version}</Version>
    <AssemblyVersion>${assemblyVersion}</AssemblyVersion>
    <FileVersion>${assemblyVersion}</FileVersion>
    <InformationalVersion>${manifest.version}</InformationalVersion>
    <IncludeSourceRevisionInInformationalVersion>false</IncludeSourceRevisionInInformationalVersion>
  </PropertyGroup>
</Project>
`;
await writeFile(new URL('Directory.Build.props', root), props);
await writeFile(lockPath, `${JSON.stringify(lock, null, 2)}\n`);
console.log(`Synchronized .NET and npm lockfile versions to ${manifest.version}.`);
