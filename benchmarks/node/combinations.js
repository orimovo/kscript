const numbers = Array.from({ length: 1500 }, (_, i) => i);
search:
for (let i = 0; i < numbers.length; i++) {
  for (let j = i + 1; j < numbers.length; j++) {
    const a = numbers[i], b = numbers[j];
    if (a + b === 2997) {
      console.log(a, b);
      break search;
    }
  }
}
