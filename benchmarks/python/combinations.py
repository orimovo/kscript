from itertools import combinations

numbers = list(range(1500))
pair = next((a, b) for a, b in combinations(numbers, 2) if a + b == 2997)
print(*pair)
