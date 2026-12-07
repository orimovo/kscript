const people = [];
for (let i = 0; i < 100000; i++) people.push({ id: i, name: `person ${i}`, tags: ['a', 'b'], score: i * 3 });
const text = JSON.stringify(people);
const back = JSON.parse(text);
let total = 0;
for (const p of back) total += p.score;
console.log(`${text.length} ${back.length} ${total}`);
