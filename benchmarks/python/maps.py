counts = {}
for i in range(500000):
    k = f"k{i % 50000}"
    counts[k] = counts.get(k, 0) + 1
found = 0
for i in range(500000):
    found += counts[f"k{i % 50000}"]
print(f"{len(counts)} {found}")
