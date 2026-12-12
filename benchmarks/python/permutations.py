from itertools import permutations

numbers = list(range(105))
triple = next((a, b, c) for a, b, c in permutations(numbers, 3) if 3 * a + 2 * b + c == 620)
print(*triple)
