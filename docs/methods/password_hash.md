# Password hashes

A password hash is what a `password` field keeps instead of the password itself: a scrambled form that can check a password but never turn back into one. A model field typed `password` hashes what is put in it before it is saved (with argon2id, unless the project's [password type](../types.md#project-defaults-in-kscriptjson) says `bcrypt`), and prints as `********`. Its methods check a password someone typed, and tell you when a hash should be made again. Signing in with [KScript.Auth](../auth.md) does all of this for you; use these when you keep passwords in a model of your own.

The examples use this model:

```kscript file=accounts.kscript
import KScript.Data

model Account {
  email: string
  password: password
}
```

## ->needs_rehash()

`->needs_rehash(algorithm?)` is true when the hash was made with weaker settings than a new hash would use, or with another algorithm when you name one. Check it when someone signs in, since that is the only time you have their password, and save it again to make a new hash:

```kscript
import KScript.Data
import "accounts.kscript"

$db->create_table(Account)
$joan = Account->create(email: 'joan@example.com', password: 'correct-horse-battery-9')
echo $joan.password->needs_rehash()           // false because it was just made with today's settings
echo $joan.password->needs_rehash('bcrypt')   // true because it was made with argon2id, not bcrypt
```

## ->verify()

`->verify(password)` is true when the password someone typed is the one the hash was made from. Comparing the field with `==` can't work, because the field holds the hash, so this is how a sign-in form checks a password:

```kscript
import KScript.Data
import "accounts.kscript"

$db->create_table(Account)
$joan = Account->create(email: 'joan@example.com', password: 'correct-horse-battery-9')
echo $joan.password->verify('correct-horse-battery-9')    // true because it is the password the hash was made from
echo $joan.password->verify('Correct-horse-battery-9')    // false because case matters in a password
echo $joan.password                                       // '********' because a hash never prints
```
