import json
people = []
for i in range(100000):
    people.append({"id": i, "name": f"person {i}", "tags": ["a", "b"], "score": i * 3})
text = json.dumps(people, separators=(',', ':'))
back = json.loads(text)
total = 0
for p in back:
    total += p["score"]
print(f"{len(text)} {len(back)} {total}")
