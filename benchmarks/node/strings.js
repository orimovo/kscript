let text = '';
for (let i = 0; i < 200000; i++) text += `word${i % 100} `;
const words = text.trim().split(' ');
let letters = 0;
for (const w of words) letters += w.length;
console.log(`${words.length} ${letters} ${text.toUpperCase().includes('WORD99')}`);
