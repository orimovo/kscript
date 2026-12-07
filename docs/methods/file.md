# Files

A file value stands for a file or folder on disk by its path, whether or not it is there yet. `@file(path)` from `KScript.IO` gives one, and so do `@files(folder)`, a storage folder's [`->file()`](/reference/methods/storage#m-file) and an upload. Its fields tell you about it, such as `.name`, `.extension`, `.size`, `.modified` and `.mime`, and its methods read, write, copy and move it. A relative path is read from the script's own folder.

For your app's own data and settings, [storage folders](/reference/methods/storage) are usually better: they live in the right place on every computer, so you never build a path yourself.

## ->copy_to()

`->copy_to(to, overwrite?)` copies the file or folder and gives the copy as a file value. `to` is a full path, or a folder that is already there to copy it into. It stops with an error when something is already at `to`, unless you pass `overwrite`:

```kscript
import KScript.IO

@write_text('report.txt', 'Q3 sales: 1200')
$backup = @file('report.txt')->copy_to('report-backup.txt')
echo $backup.name             // 'report-backup.txt' because the copy has the new name
echo $backup->read_text()     // 'Q3 sales: 1200' because a copy has the same text
```

## ->delete()

`->delete()` deletes the file, or the folder and everything in it, and is true when something was there to delete. Deleting what isn't there is not an error, so a clean-up step can run twice safely:

```kscript
import KScript.IO

@write_text('old-export.csv', 'id,name')
echo @file('old-export.csv')->delete()    // true because the file was there
echo @file('old-export.csv')->delete()    // false because the first call deleted it
echo @exists('old-export.csv')            // false because it is gone
```

## ->join()

`->join(parts)` gives a file value for a path inside this one, with the right separator for the computer. Parts can be separate arguments or one list. Use it to build paths from a folder and names, never by adding text with `/`:

```kscript
import KScript.IO

$reports = @file('reports')
echo $reports->join('2026', 'q3.pdf').name                    // 'q3.pdf' because the last part is the file's name
echo $reports->join(['2026', 'q3.pdf']) == $reports->join('2026', 'q3.pdf')   // true because a list joins the same way
```

## ->move_to()

`->move_to(to, overwrite?)` moves or renames the file or folder and gives it at its new place. `to` is a full path, or a folder that is already there to move it into. Use it to publish a draft under its final name:

```kscript
import KScript.IO

@write_text('draft.txt', 'Dear Ann')
$letter = @file('draft.txt')->move_to('letter.txt')
echo $letter.name             // 'letter.txt' because the file was renamed
echo @exists('draft.txt')     // false because moving leaves nothing behind
```

## ->read_bytes()

`->read_bytes()` gives every byte of the file as a base64 value, so files that aren't text, such as images and zip files, come back unchanged. Send it in JSON, or `->decode()` it when you know it is text:

```kscript
import KScript.IO

@write_text('greeting.txt', 'hi')
$bytes = @file('greeting.txt')->read_bytes()
echo $bytes                   // 'aGk=' because the two bytes of hi are written as base64
echo $bytes->decode()         // 'hi' because decoding reads the bytes as text
```

## ->read_json()

`->read_json(as?)` reads the file as JSON into maps and lists. With `as:` a type, the data is checked and turned into records, so a file with a missing or wrong field stops with a clear error instead of failing later:

```kscript
import KScript.IO

type Settings {
  theme: string
  font_size: int
}

@write_json('settings.json', { theme: 'dark', font_size: 14 })
echo @file('settings.json')->read_json().theme                    // 'dark' because the file holds it
echo @file('settings.json')->read_json(as: Settings)->type()      // 'Settings' because as: made it a record
```

## ->read_lines()

`->read_lines()` gives the file's lines as a list of text, without the line breaks. It is the usual start for a file with one thing per line, such as a shopping list or a log:

````kscript
import KScript.IO

$list = ```text
milk
eggs
bread
```
@write_text('shopping.txt', $list)
echo @file('shopping.txt')->read_lines()              // ['milk', 'eggs', 'bread'] because each line is an item
echo @file('shopping.txt')->read_lines()->count()     // 3 because there are three lines
````

## ->read_text()

`->read_text()` gives the file's text, read as UTF-8. Use it for files you treat as one piece, such as a template or a note; [`->read_lines()`](#-read_lines) splits it for you:

```kscript
import KScript.IO

@write_text('note.txt', 'Back at 5')
echo @file('note.txt')->read_text()       // 'Back at 5' because that is all the file holds
```

## ->relative_to()

`->relative_to(folder)` gives the file's path from a folder, with the computer's separator between the parts: `2026/q3.pdf` on macOS and Linux, `2026\q3.pdf` on Windows. It suits showing short paths to people, or keeping paths that still work when the whole folder moves:

```kscript
import KScript.IO

$invoice = @file('reports/2026/q3.pdf')
$short = $invoice->relative_to('reports')
echo $short->starts_with('2026')     // true because the path starts inside reports
echo $short->ends_with('q3.pdf')      // true because it still ends with the file's name
```

## ->sha256()

`->sha256()` gives the SHA-256 hash of the file's bytes as 64 hex characters. Two files with the same hash have the same bytes, so use it to find duplicates, or to check that a download is the file its publisher meant:

```kscript
import KScript.IO

@write_text('one.txt', 'a')
@write_text('two.txt', 'a')
echo @file('one.txt')->sha256()                               // 'ca978112ca1bbdcafac231b39a23dc4da786eff8147c4e72b9807785afee48bb' because that is the hash of the single byte a
echo @file('one.txt')->sha256() == @file('two.txt')->sha256()  // true because both files hold the same bytes
```

## ->write_text()

`->write_text(text)` writes text to the file, replacing what was there, makes any folders the path goes through, and gives the file back. That lets you write and then use the file in one line:

```kscript
import KScript.IO

$today = @file('notes/today.txt')->write_text('Buy milk')
echo $today->read_text()      // 'Buy milk' because it was just written
echo $today.size              // 8 because 'Buy milk' is 8 bytes
```
