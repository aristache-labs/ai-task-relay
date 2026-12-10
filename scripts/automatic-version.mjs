import {execFileSync} from 'node:child_process';
import {readFileSync, writeFileSync} from 'node:fs';

const git = (...args) => execFileSync('git', args, {encoding:'utf8'}).trim();
const marker = '.changeset/last-versioned-commit';
const baseline = readFileSync(marker,'utf8').trim();
git('merge-base','--is-ancestor',baseline,'HEAD');
const hashes = git('rev-list','--reverse','--no-merges',`${baseline}..HEAD`).split('\n').filter(Boolean);
// Only these conventional-commit types make a release; docs/test/ci/chore/style alone never bump.
const sections = [['feat','Added'],['fix','Fixed'],['perf','Changed'],['refactor','Changed']];
const commits = hashes.map(hash => ({hash, subject:git('show','-s','--format=%s',hash)}))
  .map(c => ({...c, type:/^(\w+)(\(.*?\))?!?:/.exec(c.subject)?.[1]}))
  .filter(c => sections.some(([type]) => type === c.type));
if (commits.length) {
  const manifest = JSON.parse(readFileSync('package.json','utf8'));
  if (!/^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)$/.test(manifest.version)) throw Error('Expected stable numeric version');
  const parts = manifest.version.split('.').map(Number);
  // Auto releases always bump patch (1.2.x). Use changesets for minor/major.
  parts[2]++;
  if(parts.some(part => part > 65534)) throw Error('Version exceeds .NET limits');
  manifest.version=parts.join('.');
  const changelog=readFileSync('CHANGELOG.md','utf8');
  const heading='# ai-task-relay';
  if(!changelog.startsWith(heading)) throw Error('Unexpected changelog heading');
  writeFileSync('package.json',JSON.stringify(manifest,null,2)+'\n');
  execFileSync(process.execPath,['scripts/sync-dotnet-version.mjs'],{stdio:'inherit'});
  const body=[...new Set(sections.map(([,title]) => title))].map(title => {
    const lines=commits.filter(c => sections.some(([type,t]) => t === title && type === c.type))
      .map(({hash,subject}) => `- ${subject.replace(/^\w+(\(.*?\))?!?:\s*/,'')} (${hash.slice(0,7)})`);
    return lines.length ? `### ${title}\n\n${lines.join('\n')}\n` : '';
  }).filter(Boolean).join('\n');
  writeFileSync('CHANGELOG.md',`${heading}\n\n## ${manifest.version}\n\n${body}\n${changelog.slice(heading.length)}`);
  writeFileSync(marker,git('rev-parse','HEAD')+'\n');
}
