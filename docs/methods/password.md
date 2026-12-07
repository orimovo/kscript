# Passwords

A `password` value holds a password someone typed. It never prints: `echo` shows `********`, logs and error messages leave it out, and it can't be joined into other text by accident. Declare a form field or a parameter as `password` and the methods below check how strong it is, hash it for storage and check it against a stored hash. [Passwords](../types.md#passwords) explains the type; [Sign-in](../auth.md) uses it for accounts.

## ->hash()

`->hash(algorithm?)` gives a hash to store instead of the password: `argon2id` by default, or `bcrypt`. Each call uses a new random salt, so the same password hashes differently every time, and the hash says which algorithm made it. Store the hash, never the password:

```kscript
$typed: password = 'correct horse battery staple'
$stored = $typed->hash()
echo $stored->starts_with('$argon2id$')     // true because argon2id is the default and the hash names it
echo $stored == $typed->hash()              // false because each hash has its own salt
```

## ->is_strong()

`->is_strong(rules...)` is true when the password passes [`->strength()`](#-strength) with the same rules. Use it in a form's check when all you need is yes or no:

```kscript
$typed: password = 'correct horse battery staple'
echo $typed->is_strong(min: 12)            // true because it is long and hard to guess
$weak: password = 'password1'
echo $weak->is_strong()                    // false because password1 is one of the best-known passwords
```

## ->needs_rehash()

`->needs_rehash(hash)` is true when a stored hash was made with weaker settings or another algorithm than [`->hash()`](#-hash) uses now. Check it after a successful sign-in, when you have the password in hand, and store a new hash if it's true, so old accounts move to the current settings:

```kscript
$typed: password = 'correct horse battery staple'
echo $typed->needs_rehash($typed->hash(algorithm: 'bcrypt'))   // true because bcrypt isn't the algorithm ->hash() uses now
echo $typed->needs_rehash($typed->hash())                      // false because a fresh hash is already up to date
```

## ->reveal()

`->reveal()` gives the password's text. Only use it to pass the password on, such as to another service's login; everywhere else, keep it as a `password` so it can't be printed or logged:

```kscript
$typed: password = 's3cret!'
echo $typed->reveal()->count()      // 7 because s3cret! is seven characters
echo "{ $typed }"                   // '********' because a password never prints
```

## ->strength()

`->strength(rules...)` says how hard the password is to guess, as `{ score, label, ok, problems }`: a score from 0 to 4, a word for it, whether it passes, and what is wrong in words a person can act on. The rules are `min` length (8 by default), `max`, `upper`, `lower`, `digit`, `symbol`, `common` (well-known passwords fail), `not` (text it mustn't contain, such as the person's name) and `score` (the lowest score that passes, 3 by default):

```kscript
$typed: password = 'password1'
$check = $typed->strength(min: 12)
echo $check.ok                       // false because password1 is short and well known
echo $check.problems->count() > 0    // true because problems says what to change
```

## ->verify()

`->verify(hash)` is true when this is the password the stored hash was made from. It takes the same time whether it matches or not, so an attacker can't learn anything from how long it takes. This is how a sign-in form checks a password:

```kscript
$stored = ('correct horse battery staple' as password)->hash()
$typed: password = 'correct horse battery staple'
echo $typed->verify($stored)                         // true because it is the password the hash was made from
echo ('Correct horse battery staple' as password)->verify($stored)   // false because one capital letter makes it a different password
```
