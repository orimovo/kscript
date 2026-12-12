const numbers = Array.from({ length: 1000000 }, (_, i) => i);
let sum = 0, count = 0;
for (const n of numbers) {
  if (n <= 10) continue;
  sum += n * 2;
  if (++count === 5) break;
}
console.log(sum);
