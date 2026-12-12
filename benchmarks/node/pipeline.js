const numbers = Array.from({ length: 1000000 }, (_, i) => i);
let sum = 0;
for (const n of numbers) {
  if (n % 2 === 0) sum += n * 3;
}
console.log(sum);
