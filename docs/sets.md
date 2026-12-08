# Sets

## Introduction

A set is a group of items where each item appears once. Adding an item that is already there does nothing, and asking whether an item is in a set is quick however big the set gets. A set is written as a list and made a set with `as set`, or by declaring a variable or field as `set`:

```kscript
$line = 'rr?gb?r'
$colours = $line->chars() as set   // ['r', '?', 'g', 'b'] because each character goes in once
echo ($colours - ['?'])->count()   // 3 because r, g and b are left once ? is taken away
```

Sets are most useful for remembering what you have already seen. `$seen: set = []` starts an empty one, `+=` adds to it and `in` checks it, and both stay quick as the set grows:

```kscript
$seen: set = []
for place in ['home', 'shop', 'home', 'park'] {
  if $place in $seen {
    echo "back at { $place }"   // back at home, once, because home was seen before
  }
  $seen += $place
}
```

`+` joins two sets, `-` takes items away, and `->intersect()` keeps the items both have. The right-hand side can be a plain list. `set(of: string)` is a set of one type, and each item is converted to it as it goes in, as with a typed list. `$set as list` gives the items back as a list. Every set method, with examples, is in [Sets](methods/set.md).

```kscript
type Post {
  title: string
  tags: set(of: string) = []
}

$post = Post({ title: 'Hello', tags: ['news', 'tech', 'news'] })
echo $post.tags                         // ['news', 'tech'] because the second 'news' is already in the set
echo $post.tags->overlaps(['tech'])     // true
echo $post.tags->is_subset(of: ['news', 'tech', 'sport']) // true because both tags are in the list
```
