const numbers = Array.from({ length: 105 }, (_, i) => i);
search:
for (const a of numbers) {
  for (const b of numbers) {
    if (a === b) continue;
    for (const c of numbers) {
      if (c === a || c === b) continue;
      if (3 * a + 2 * b + c === 620) {
        console.log(a, b, c);
        break search;
      }
    }
  }
}
