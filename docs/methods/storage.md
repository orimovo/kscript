# Storage folders

A storage value is one of your app's own folders, such as the one for its data or its settings, with methods that read and write the files in it by name. `@storage(kind)` from `KScript.Storage` gives one: `data` for what the app makes and keeps, `config` for settings, `cache` for what can be rebuilt, and `logs`. The folder is in the usual place for the computer it runs on and is named after the app, so scripts never build paths themselves. [Storage](../storage.md) explains where each folder lives and how to move them.

Names are relative to the folder, and can go into folders inside it, such as `'notes/today.txt'`. Writes replace a file safely: a crash halfway leaves the old file, never half of the new one.

## ->clear()

`->clear()` deletes everything in the folder and gives how many files it deleted. It fits the `cache` folder best, whose files can always be built again, such as resized thumbnails after the sizes change:

```kscript
import KScript.Storage

$thumbnails = @storage(cache)->folder('thumbnails')
$thumbnails->write('cat-small.png', 'small')
$thumbnails->write('cat-large.png', 'large')
echo $thumbnails->clear()         // 2 because the folder held two files
echo $thumbnails->list()          // [] because both were deleted
```

## ->copy()

`->copy(from, to, overwrite?)` copies a file or folder to another name inside the folder. It stops with an error when something is already at `to`, unless you pass `overwrite`. Use it to keep a backup before changing a file:

```kscript
import KScript.Storage

$data = @storage(data)
$data->write('budget.json', '{ "rent": 950 }')
$data->copy('budget.json', 'backups/budget.json')
echo $data->read('backups/budget.json', as: text)  // '{ "rent": 950 }' because the copy has the same text
```

## ->delete()

`->delete(name)` deletes a file, or a folder and everything in it, and is true when something was there to delete. Deleting something that isn't there is not an error, so you don't need to check first:

```kscript
import KScript.Storage

$data = @storage(data)
$data->write('drafts/letter.txt', 'Dear Ann')
echo $data->delete('drafts')      // true because the drafts folder was there
echo $data->delete('drafts')      // false because it was already deleted
```

## ->exists()

`->exists(name?)` is true when the file is in the folder. Without a name, it asks about the folder itself, which only appears once something is written to it. Use it to tell a first run from a later one:

```kscript
import KScript.Storage

$config = @storage(config)
echo $config->exists('settings.json')         // false because nothing has been saved yet
$config->write('settings.json', { theme: 'dark' })
echo $config->exists('settings.json')         // true because it was just written
```

## ->file()

`->file(name)` gives a file in the folder as a file value, with fields such as `.name`, `.size`, `.modified` and `.mime`, and the [file methods](file.md). Use it when you need to know about a file, not just its text, such as its size before sending it:

```kscript
import KScript.Storage

$data = @storage(data)
$data->write('notes.txt', 'Buy milk')
$notes = $data->file('notes.txt')
echo $notes.size          // 8 because 'Buy milk' is 8 bytes
echo $notes.mime          // 'text/plain' because the .txt ending says it is plain text
```

## ->folder()

`->folder(name)` gives a folder inside this one as a storage value of its own, with the same methods. Hand it to the part of an app that owns that folder, so it can use short names without knowing where the folder sits:

```kscript
import KScript.Storage

$data = @storage(data)
$invoices = $data->folder('invoices')
$invoices->write('2026-03.txt', 'Total: 420')
echo $data->list(recursive)           // ['invoices/2026-03.txt'] because the file is in the invoices folder
```

## ->list()

`->list(pattern?, recursive?)` gives the names of the files in the folder, sorted. `pattern` keeps the names that fit a wildcard such as `'*.json'`, or a regex matched against the whole name, and `recursive` looks inside the folders within it too:

```kscript
import KScript.Storage

$data = @storage(data)
$data->write('settings.json', '{}')
$data->write('notes.txt', 'Buy milk')
$data->write('archive/old.txt', 'Sold out')
echo $data->list()                        // ['notes.txt', 'settings.json'] because files inside folders need recursive
echo $data->list('*.txt', recursive)      // ['archive/old.txt', 'notes.txt'] because recursive looks inside archive
```

## ->move()

`->move(from, to, overwrite?)` moves or renames a file or folder inside the folder. Like [`->copy()`](#-copy), it stops when something is already at `to` unless you pass `overwrite`. Use it to file things away, such as moving a paid invoice into its own folder:

```kscript
import KScript.Storage

$data = @storage(data)
$data->write('invoice-17.txt', 'Total: 42')
$data->move('invoice-17.txt', 'paid/invoice-17.txt')
echo $data->list(recursive)           // ['paid/invoice-17.txt'] because the file was moved, not copied
```

## ->path_of()

`->path_of(name)` gives the full path of a file in the folder, for passing to something outside KScript.Storage, such as a command or a library that wants a path. The folder's own path is its `.path` field:

```kscript
import KScript.Storage

$data = @storage(data)
$path = $data->path_of('notes/today.txt')
echo $path->ends_with('today.txt')                // true because the name is added to the data folder's path
echo $path->starts_with($data.path)               // true because the file is inside the folder
```

## ->read()

`->read(name, default?, as?)` reads a file in the format its extension names, as `@read()` does: `settings.json` as JSON, `notes.txt` as text, and photos as a base64 value of their bytes. `as:` names the format when the extension doesn't say it (`text`, `lines`, `json`, `yaml`, `csv`, `env` or `bytes`), or a type the data is checked against and turned into records, so a hand-edited settings file with a mistake stops with a clear error. When the file isn't there yet, it gives `default`, `null` unless you pass one, so the first run of an app needs no special case:

```kscript
import KScript.Storage

type Settings {
  theme: string
  font_size: int
}

$data = @storage(data)
echo $data->read('todo.txt', default: 'Nothing to do')    // 'Nothing to do' because the file isn't there yet
$data->write('todo.txt', 'Water the plants')
echo $data->read('todo.txt')                              // 'Water the plants' because a .txt file is read as text
echo $data->read('todo.txt', as: bytes)->decode()         // 'Water the plants' because the bytes decode back to the text

$config = @storage(config)
$config->write('settings.json', { theme: 'dark', font_size: 14 })
$settings = $config->read('settings.json', as: Settings)
echo $settings.font_size                  // 14 because the file holds it
echo $settings->type()                    // 'Settings' because as: turned the map into a record
echo $config->read('missing.json', default: { theme: 'light' }).theme    // 'light' because the file isn't there
```

## ->write()

`->write(name, value, as?, headers?, append?)` writes a value to a file, replacing what was there, and makes any folders the name goes through. Text is written as it is, a base64 value (such as an upload's `.bytes`) as its exact bytes, and maps, lists and records in the format the extension names, so `settings.json` gets indented JSON. It replaces the file safely, so a crash halfway never leaves half a file. `append` adds text to the end instead, making the file when it isn't there, which suits logs that only grow:

```kscript
import KScript.Storage

$data = @storage(data)
$data->write('notes/today.txt', 'Buy milk')
$data->write('notes/today.txt', 'Buy eggs')
echo $data->read('notes/today.txt')       // 'Buy eggs' because the second write replaced the first

$data->write('avatars/ann.bin', 'hello'->to_base64())
echo $data->file('avatars/ann.bin').size  // 5 because the five bytes of hello were written as they were

$config = @storage(config)
$config->write('settings.json', { theme: 'dark', font_size: 14 })
echo $config->read('settings.json')      // { theme: 'dark', font_size: 14 } because the map was written whole as JSON

$logs = @storage(logs)
$logs->write('orders.csv', 'A-104,', append)
$logs->write('orders.csv', 'A-105,', append)
echo $logs->read('orders.csv', as: text)  // 'A-104,A-105,' because each call added to the end
```
