# Users

`@users()` from `KScript.Auth` gives the app's user store: the accounts people sign in to, each with an `id`, an `email`, a `name` and a hashed password. Its methods find, change and delete users, for admin pages, scripts and tests. Signing up and in goes through `@register()`, `@attempt()` and `@login()`, which also start a session and count failed tries. [Users](../auth.md#users) covers where they are kept.

The examples make their users with `@register(email, password)`. A password must pass the project's `password` type, so they use long ones.

## ->all()

`->all()` gives every user, oldest first. Use it for an admin list of accounts, or to send a notice to everyone:

```kscript
import KScript.Auth

@register('ann@example.com', 'correct-horse-battery-9')
@register('bo@example.com', 'purple-kettle-garden-4')
echo @users()->all()->map(.email)     // ['ann@example.com', 'bo@example.com'] because Ann signed up first
```

## ->count()

`->count()` gives how many users there are. Use it on a dashboard, or in a test to check that signing up made exactly one account:

```kscript
import KScript.Auth

echo @users()->count()                // 0 because no one has signed up yet
@register('ann@example.com', 'correct-horse-battery-9')
echo @users()->count()                // 1 because Ann has an account now
```

## ->delete()

`->delete(id)` deletes a user, with their sessions, API tokens and reset tokens, and is true when there was one. Use it when someone closes their account:

```kscript
import KScript.Auth

$ann = @register('ann@example.com', 'correct-horse-battery-9')
echo @users()->delete($ann.id)        // true because Ann's account was there
echo @users()->find($ann.id)          // null because it is gone
```

## ->find()

`->find(id)` gives the user with this id, or `null` when there isn't one. Ids don't change, so keep a user's id in your own records and find them by it later:

```kscript
import KScript.Auth

$ann = @register('ann@example.com', 'correct-horse-battery-9')
echo @users()->find($ann.id).email    // 'ann@example.com' because the id belongs to Ann
echo @users()->find('no-such-id')     // null because no user has that id
```

## ->find_email()

`->find_email(email)` gives the user with this email, or `null`. Case doesn't matter, since people type their address in different ways. Use it on a "forgot password" form, or before inviting someone who may already have an account:

```kscript
import KScript.Auth

@register('ann@example.com', 'correct-horse-battery-9')
echo @users()->find_email('Ann@Example.com').email    // 'ann@example.com' because case doesn't matter
echo @users()->find_email('bo@example.com')           // null because Bo hasn't signed up
```

## ->set_password()

`->set_password(id, password)` gives a user a new password and gives the user back. The password is checked by the project's `password` type and hashed, so it is never kept as typed. Use it on a "change password" page:

```kscript
import KScript.Auth

$ann = @register('ann@example.com', 'correct-horse-battery-9')
@users()->set_password($ann.id, 'new-horse-battery-77')
echo @users()->verify('ann@example.com', 'new-horse-battery-77').email     // 'ann@example.com' because the new password works
echo @users()->verify('ann@example.com', 'correct-horse-battery-9')        // null because the old one doesn't any more
```

## ->update()

`->update(id, fields)` changes a user's fields and gives the user back; `null` removes a field. A new email is checked as `@register()` checks one. Use it on a profile page:

```kscript
import KScript.Auth

$ann = @register('ann@example.com', 'correct-horse-battery-9')
$ann = @users()->update($ann.id, name: 'Ann Lee')
echo $ann.name        // 'Ann Lee' because the name was changed
echo $ann.email       // 'ann@example.com' because fields you don't name stay as they were
```

## ->verify()

`->verify(email, password)` gives the user with this email and password, or `null`. Unlike `@attempt()`, it doesn't sign them in or count failed tries, so use it to ask for the password again before something serious, such as deleting the account:

```kscript
import KScript.Auth

@register('ann@example.com', 'correct-horse-battery-9')
echo @users()->verify('ann@example.com', 'correct-horse-battery-9').email  // 'ann@example.com' because the password is right
echo @users()->verify('ann@example.com', 'wrong-password')                 // null because the password is wrong
```
