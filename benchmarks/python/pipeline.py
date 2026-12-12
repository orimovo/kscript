numbers = list(range(1_000_000))
print(sum(n * 3 for n in numbers if n % 2 == 0))
