limit = 2000000
composite = []
for i in range(limit + 1):
    composite.append(False)
count = 0
for i in range(2, limit + 1):
    if composite[i]:
        continue
    count += 1
    for j in range(i * i, limit + 1, i):
        composite[j] = True
print(count)
