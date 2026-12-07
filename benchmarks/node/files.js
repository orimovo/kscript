const fs = require('fs'), os = require('os'), path = require('path');
const file = path.join(os.tmpdir(), 'node-bench-files.txt');
const lines = [];
for (let i = 0; i < 200000; i++) lines.push(`${i},line ${i}`);
fs.writeFileSync(file, lines.join('\n'));
let total = 0;
for (const line of fs.readFileSync(file, 'utf8').split('\n')) total += parseInt(line.split(',')[0], 10);
fs.unlinkSync(file);
console.log(total);
