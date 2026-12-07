# URLs

A `url` value is a web address such as `https://example.com/docs?page=2#intro`. Declaring a value as `url` checks it when it is set, and its parts are fields: `.scheme`, `.host`, `.port`, `.path`, `.query` (a map) and `.fragment`. The methods below make new addresses from it without cutting and joining text, so the escaping is always right.

## ->join()

`->join(path)` gives the address a link to `path` leads to from this one, the way a browser follows a relative link: `../img/a.png` steps up a folder, and `/about` starts again from the top of the site:

```kscript
$page: url = 'https://example.com/docs/guide/start'
echo $page->join('next')          // 'https://example.com/docs/guide/next' because a plain name replaces the last part
echo $page->join('../blog/')      // 'https://example.com/docs/blog/' because .. steps up out of guide
echo $page->join('/about')        // 'https://example.com/about' because / starts from the top of the site
```

## ->with()

`->with(path?, query?, fragment?)` gives the address with parts changed: a new path, query values added or replaced (`null` removes one), or a new fragment (empty removes it). Use it to build the link to the next page of results:

```kscript
$results: url = 'https://example.com/search?q=tea&page=2'
echo $results->with(query: { page: 3 })            // 'https://example.com/search?q=tea&page=3' because page is replaced and q is kept
echo $results->with(path: '/shop', fragment: 'top') // 'https://example.com/shop?q=tea&page=2#top' because the query stays as it was
```

## ->without()

`->without(query?, fragment?)` gives the address without parts: the whole query or fragment as flags (`->without(query, fragment)`), or only some query values by name (`->without(query: ['page'])`). Use it to make a clean link to share, or a cache key:

```kscript
$link: url = 'https://example.com/docs?page=2&ref=mail#intro'
echo $link->without(query, fragment)       // 'https://example.com/docs' because both are dropped
echo $link->without(query: ['ref'])        // 'https://example.com/docs?page=2#intro' because only ref goes
```
