// Applies one mutation of mutations.json to a copy of the tree: the "from" text must occur exactly once, so a
// mutation that no longer matches the code fails loudly instead of testing nothing.
//   node apply.mjs <mutations.json> <id> <tree root>
import { readFileSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';

const [list, id, root] = process.argv.slice(2);
const mutation = JSON.parse(readFileSync(list, 'utf8')).find((m) => m.id === id);
if (!mutation) throw new Error(`no mutation ${id}`);
const path = join(root, mutation.file);
const source = readFileSync(path, 'utf8');
const count = source.split(mutation.from).length - 1;
if (count !== 1) throw new Error(`${id}: expected the text once in ${mutation.file}, found it ${count} times`);
writeFileSync(path, source.replace(mutation.from, mutation.to));
console.log(`${id} applied: ${mutation.what}`);
