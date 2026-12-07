# Types

A type you declare, such as `type User { login: string }`, is a value as well: `User` can be passed around, and the methods below ask it about data. Use them to check data before you turn it into records, to ask whether a record is of a type, and to describe the type to another program as JSON Schema. [Types and validation](../types.md) covers declaring them.

## ->check()

`->check(data)` gives the problems that stop the data fitting the type, each as `{ path, field, message }`, or an empty list when it fits. Unlike turning the data into a record, it doesn't stop the script, so you can show every problem at once, such as on a form:

```kscript
type User {
  login: string
  id: int
}

echo User->check({ login: 'joan', id: 7 })                           // [] because both fields fit
echo User->check({ login: 'joan', id: 'seven' })->map(.field)        // ['id'] because seven isn't an int
```

## ->is()

`->is(value)` is true when the value is a record of this type, or of a type built on it with `with [...]`. Given a type instead of a value, it is true when that type is this one or is built on it:

```kscript
type User {
  login: string
}

type Admin with [User] {
  level: int
}

$joan = Admin({ login: 'joan', level: 2 })
echo User->is($joan)       // true because an Admin is built on User
echo Admin->is(User)       // false because a User isn't built on Admin
```

## ->schema()

`->schema()` gives the type as a JSON Schema map, the form other programs, form builders and AI tools read. Required fields are listed under `required`, and an optional field (`id?: int`) is left out of it:

```kscript
type User {
  login: string
  id?: int
}

echo User->schema().required                  // ['login'] because id is optional
echo User->schema().properties.id.type        // 'integer' because an int is an integer in JSON Schema
```
