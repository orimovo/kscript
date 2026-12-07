const counts = new Map();
for (let i = 0; i < 500000; i++) { const k = `k${i % 50000}`; counts.set(k, (counts.get(k) ?? 0) + 1); }
let found = 0;
for (let i = 0; i < 500000; i++) found += counts.get(`k${i % 50000}`);
console.log(`${counts.size} ${found}`);
