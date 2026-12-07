numbers = []
for i in range(1000000):
    numbers.append(i)
evens = list(map(lambda n: n * 3, filter(lambda n: n % 2 == 0, numbers)))
print(f"{len(numbers)} {sum(evens)} {max(numbers)}")
