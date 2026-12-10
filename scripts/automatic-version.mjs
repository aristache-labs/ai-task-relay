import {execFileSync} from 'node:child_process';
import {readFileSync, writeFileSync} from 'node:fs';

const git = (...args) => execFileSync('git', args, {encoding:'utf8'}).trim();
const marker = '.changeset/last-versioned-commit';
const baseline = readFileSync(marker,'utf8').trim();
git('merge-base','--is-ancestor',baseline,'HEAD');
const hashes = git('rev-list','--reverse','--no-merges',`${baseline}..HEAD`).split('\n').filter(Boolean);
const commits = hashes.map(hash => ({hash, message:git('show','-s','--format=%B',hash)}))
  .filter(commit => !/^chore\(release\): version /.test(commit.message));
if (commits.length) {
  const manifest = JSON.parse(readFileSync('package.json','utf8'));
  if (!/^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)$/.test(manifest.version)) throw Error('Expected stable numeric version');
  const parts = manifest.version.split('.').map(Number);
  const breaking = commits.some(({message}) => /^[a-z]+(?:\([^\n]*\))?!:|^BREAKING[ -]CHANGE:/m.test(message));
  const feature = commits.some(({message}) => /^feat(?:\([^\n]*\))?:/.test(message));
  const index = breaking ? 0 : feature ? 1 : 2;
  parts[index]++;
  parts.fill(0,index+1);
  if(parts.some(part => part > 65534)) throw Error('Version exceeds .NET limits');
  manifest.version=parts.join('.');
  const changelog=readFileSync('CHANGELOG.md','utf8');
  const heading='# ai-task-relay';
  if(!changelog.startsWith(heading)) throw Error('Unexpected changelog heading');
  writeFileSync('package.json',JSON.stringify(manifest,null,2)+'\n');
  execFileSync(process.execPath,['scripts/sync-dotnet-version.mjs'],{stdio:'inherit'});
  const bullets=commits.map(({hash,message}) => `- ${message.split('\n')[0]} (${hash.slice(0,7)})`).join('\n');
  writeFileSync('CHANGELOG.md',`${heading}\n\n## ${manifest.version}\n\n${bullets}\n${changelog.slice(heading.length)}`);
  writeFileSync(marker,git('rev-parse','HEAD')+'\n');
}
