const numbers = [];
for (let i = 0; i < 1000000; i++) numbers.push(i);
const evens = numbers.filter(n => n % 2 === 0).map(n => n * 3);
console.log(`${numbers.length} ${evens.reduce((a, b) => a + b, 0)} ${Math.max(...numbers.slice(-10))}`);
