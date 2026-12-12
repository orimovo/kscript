from itertools import islice

numbers = list(range(1_000_000))
matches = (n * 2 for n in numbers if n > 10)
print(sum(islice(matches, 5)))
