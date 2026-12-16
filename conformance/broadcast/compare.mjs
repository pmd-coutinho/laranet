// Diffs two differential.mjs transcripts line by line. Every differing line must be listed in
// expected-differences.json (scenario -> [{reverb, laranet, why}]); anything else fails the run.
//   node compare.mjs <reverb.json> <laranet.json> <expected-differences.json> [--partial]
// --partial compares only the scenarios the LaraNet transcript has (the mutation self-test records a few).
import { readFileSync, writeFileSync } from 'node:fs';

const [reverbPath, laranetPath, expectedPath, flag] = process.argv.slice(2);
const partial = flag === '--partial';
const reverb = JSON.parse(readFileSync(reverbPath, 'utf8'));
const laranet = JSON.parse(readFileSync(laranetPath, 'utf8'));
const expected = JSON.parse(readFileSync(expectedPath, 'utf8'));
const unexpected = [];
const report = [];
let documented = 0;
const scenarios = Object.keys(reverb).filter((s) => !partial || s in laranet);
for (const scenario of scenarios) {
  const r = reverb[scenario];
  const l = laranet[scenario] ?? [];
  const allowed = expected[scenario] ?? [];
  for (let i = 0; i < Math.max(r.length, l.length); i++) {
    if (r[i] === l[i]) continue;
    // D2: two adjacent lines of different sockets in the other order is timing across sockets, not a difference
    // in either socket's own sequence.
    const who = (line) => line?.split(' ', 1)[0];
    if (r[i] !== undefined && r[i] === l[i + 1] && r[i + 1] === l[i] && who(r[i]) !== who(r[i + 1])) {
      report.push(`${scenario}[${i}..${i + 1}] reordered across sockets (D2): ${who(r[i])} / ${who(r[i + 1])}`);
      i++;
      continue;
    }
    const match = allowed.find((d) => (d.reverb ?? null) === (r[i] ?? null) && (d.laranet ?? null) === (l[i] ?? null));
    report.push(`${scenario}[${i}]\n  reverb:  ${r[i] ?? '(none)'}\n  laranet: ${l[i] ?? '(none)'}\n  ${match ? 'documented: ' + match.why : 'UNDOCUMENTED'}`);
    if (match) documented++;
    else unexpected.push(`${scenario}[${i}]`);
  }
}
const lines = scenarios.reduce((n, s) => n + reverb[s].length, 0);
// The verdict leads the summary, so a recorded diff.txt says whether the run passed (R1 committed a failing one).
const verdict = unexpected.length > 0 ? `FAIL (undocumented: ${unexpected.join(', ')})` : 'PASS';
const summary = `${verdict}: ${scenarios.length} scenarios, ${lines} Reverb lines, ${documented} documented differences, ${unexpected.length} undocumented`;
writeFileSync(laranetPath.replace(/laranet\.json$/, 'diff.txt'), report.join('\n') + `\n\n${summary}\n`);
console.log(report.join('\n'));
console.log(summary);
process.exit(unexpected.length > 0 ? 1 : 0);
