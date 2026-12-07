import os, tempfile
path = os.path.join(tempfile.gettempdir(), 'python-bench-files.txt')
lines = []
for i in range(200000):
    lines.append(f"{i},line {i}")
with open(path, 'w') as f:
    f.write("\n".join(lines))
total = 0
with open(path) as f:
    for line in f.read().split("\n"):
        total += int(line.split(',')[0])
os.remove(path)
print(total)
