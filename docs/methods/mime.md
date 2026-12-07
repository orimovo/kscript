# Media types

A `mime` value is a media type, such as `'text/html'` or `'image/png'`: what an upload or a response holds. Declaring a value as `mime` checks it when it is set, and parameters such as `; charset=utf-8` are kept apart from the type itself.

## ->is()

`->is(pattern)` is true when the type matches the pattern: an exact type such as `text/html`, a family such as `image/*`, or `*/*` for anything. Use it to accept only images for an avatar, or only JSON from an API:

```kscript
$page: mime = 'text/html; charset=utf-8'
echo $page->is('text/*')          // true because text/html is in the text family, whatever its charset
echo $page->is('image/*')         // false because a web page isn't an image
```
