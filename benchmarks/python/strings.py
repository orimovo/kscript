text = ''
for i in range(200000):
    text += f"word{i % 100} "
words = text.strip().split(' ')
letters = 0
for w in words:
    letters += len(w)
print(f"{len(words)} {letters} {'true' if 'WORD99' in text.upper() else 'false'}")
