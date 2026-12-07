# Slash paths

A `slash_path` is a path made of names separated by `/`, such as `/docs/guides/start` or a folder path inside an app. Declaring a value as `slash_path` tidies it when it is set: doubled slashes go and `..` is worked out. It is the same on every computer, unlike a file path, so it suits routes, menus and the places in a tree of notes. [Slash paths](../types.md#slash-paths) explains more.

## ->is_within()

`->is_within(other)` is true when the path is the other one or sits under it. Names are compared exactly, case included, and whole names only, so `/docs2` isn't within `/docs`. Use it to highlight the menu entry a page belongs to:

```kscript
$page: slash_path = '/My Apps/Notes/Today'
echo $page->is_within('/My Apps')       // true because Notes/Today sits under My Apps
echo $page->is_within('/My')            // false because My Apps is one whole name, not My
```

## ->join()

`->join(more)` gives the path with more names added on the end, then tidied, so `..` steps back up. A `/` at the start of `more` is ignored, so joining never jumps back to the top by accident:

```kscript
$page: slash_path = '/My Apps/Notes/Today'
echo $page->join('../Tomorrow')        // '/My Apps/Notes/Tomorrow' because .. steps back out of Today
echo $page->join('/Draft')             // '/My Apps/Notes/Today/Draft' because the leading / is ignored
```
