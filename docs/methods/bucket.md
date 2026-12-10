# Buckets

A bucket value is a bucket on an S3-compatible server, such as AWS S3, MinIO, Cloudflare R2 or Backblaze B2, with the same methods an [app folder](storage.md) has for reading and writing files, plus `->url()` for handing a file to a browser. `@bucket()` from `KScript.Storage` gives the bucket your project's config names, and `@bucket('name')` another bucket on the same server. Keep uploads, reports and backups in one when the app runs on more than one machine, or in a container that can be replaced. [Buckets on S3 and MinIO](../storage.md#buckets-on-s3-and-minio) explains the settings.

The examples here use MinIO on this machine, with the settings below in `kscript.json`. A name is the object's key in the bucket, and names with `/` in them, such as `'avatars/ann.png'`, act as folders.

```json file=kscript.json
{
  "config": {
    "storage": {
      "s3": {
        "endpoint": "http://localhost:9000",
        "key": "minioadmin",
        "secret": "minioadmin",
        "bucket": "uploads"
      }
    }
  }
}
```

## ->clear()

`->clear()` deletes every object in the bucket, or in the folder it is called on, and gives how many it deleted. Call it on a folder of things that can be made again, such as thumbnails after their sizes change, rather than on the whole bucket:

```kscript
import KScript.Storage

$thumbnails = @bucket()->folder('thumbnails')
$thumbnails->write('cat-small.png', 'small')
$thumbnails->write('cat-large.png', 'large')
echo $thumbnails->clear()         // 2 because the folder held two objects
echo $thumbnails->list()          // [] because both were deleted
```

## ->copy()

`->copy(from, to, overwrite?)` copies an object, or a folder of them, to another name in the bucket. The server makes the copy itself, so nothing is downloaded. It stops with an error when something is already at `to`, unless you pass `overwrite`. Use it to keep the original before changing a file:

```kscript
import KScript.Storage

$files = @bucket()
$files->write('budget.json', { rent: 950 })
$files->copy('budget.json', 'backups/budget.json')
echo $files->read('backups/budget.json').rent    // 950 because the copy holds the same JSON
```

## ->delete()

`->delete(name)` deletes an object, or a folder and every object in it, and is true when there was something to delete. Deleting what isn't there is not an error, so there's no need to check first:

```kscript
import KScript.Storage

$files = @bucket()
$files->write('drafts/letter.txt', 'Dear Ann')
echo $files->delete('drafts')      // true because the drafts folder held a letter
echo $files->delete('drafts')      // false because it was already deleted
```

## ->exists()

`->exists(name?)` is true when the object, or a folder of them, is in the bucket. Without a name it asks about the bucket itself, which tells a health check whether the server is reachable and the bucket made:

```kscript
import KScript.Storage

$files = @bucket()
echo $files->exists()                     // true because the uploads bucket is there
echo $files->exists('report.pdf')         // false because nothing has been written yet
$files->write('report.pdf', 'JVBERi0='->to_base64())
echo $files->exists('report.pdf')         // true because it was just written
```

## ->folder()

`->folder(name)` gives a folder inside the bucket as a bucket value of its own, with the same methods, reading and writing names under that folder. Hand it to the part of an app that owns that folder, so it can use short names; its `.prefix` field says where it is:

```kscript
import KScript.Storage

$avatars = @bucket()->folder('avatars')
$avatars->write('ann.png', 'aGVsbG8='->to_base64())
echo $avatars.prefix                      // 'avatars' because that is the folder's name in the bucket
echo @bucket()->list(recursive)           // ['avatars/ann.png'] because the object went into the folder
```

## ->list()

`->list(pattern?, recursive?)` gives the names of the objects in the bucket or folder, sorted. `pattern` keeps the names that fit a wildcard such as `'*.pdf'`, or a regex matched against the whole name, and `recursive` looks inside folders too. Large buckets are read a page at a time, so every name comes back:

```kscript
import KScript.Storage

$files = @bucket()
$files->write('notes.txt', 'Buy milk')
$files->write('settings.json', { theme: 'dark' })
$files->write('archive/old.txt', 'Sold out')
echo $files->list()                       // ['notes.txt', 'settings.json'] because objects in folders need recursive
echo $files->list('*.txt', recursive)     // ['archive/old.txt', 'notes.txt'] because recursive looks inside archive
```

## ->move()

`->move(from, to, overwrite?)` moves or renames an object, or a folder of them, inside the bucket. Like [`->copy()`](#-copy), it stops when something is already at `to` unless you pass `overwrite`. Use it to file things away, such as moving an upload into place once it has been checked:

```kscript
import KScript.Storage

$files = @bucket()
$files->write('incoming/photo.png', 'aGVsbG8='->to_base64())
$files->move('incoming/photo.png', 'avatars/ann.png')
echo $files->list(recursive)              // ['avatars/ann.png'] because the object was moved, not copied
```

## ->read()

`->read(name, default?, as?)` reads an object in the format its name's extension says, as `@read()` reads a file: `settings.json` as JSON, `notes.txt` as text, and images, PDFs and zip files as a base64 value of their bytes. `as:` names the format when the extension doesn't say it, or a type the data is checked against. When the object isn't there, it gives `default`, `null` unless you pass one:

```kscript
import KScript.Storage

type Settings {
  theme: string
}

$files = @bucket()
echo $files->read('todo.txt', default: 'Nothing to do')   // 'Nothing to do' because the object isn't there yet
$files->write('todo.txt', 'Water the plants')
echo $files->read('todo.txt')                             // 'Water the plants' because a .txt object is read as text
$files->write('settings.json', { theme: 'dark' })
echo $files->read('settings.json', as: Settings)->type()  // 'Settings' because as: turned the map into a record
```

## ->url()

`->url(name, expires?)` gives an object's address. Without `expires`, it is the plain address, which a browser can open only when the bucket is public or a CDN stands in front of it (set `url` in the bucket's settings to use the CDN's address). With `expires`, it is a signed address that anyone can open for that long, at most `7d`, even in a private bucket: hand one to a person who should download one file:

```kscript
import KScript.Storage

$files = @bucket()
echo $files->url('reports/june.pdf')                        // 'http://localhost:9000/uploads/reports/june.pdf' because MinIO serves the bucket by path
$link = $files->url('reports/june.pdf', expires: 1h)
echo $link->contains('X-Amz-Expires=3600')                  // true because the link works for 3600 seconds
```

## ->write()

`->write(name, value, as?, headers?)` writes a value to an object, replacing what was there. Text is written as it is, a base64 value (such as an upload's `.bytes`) as its exact bytes, and maps, lists and records in the format the extension names, so `settings.json` gets JSON. The object's type comes from its extension, so a browser shows a `.png` as an image. An object can't be added to, so there is no `append`:

```kscript
import KScript.Storage

$files = @bucket()
$files->write('notes/today.txt', 'Buy milk')
$files->write('notes/today.txt', 'Buy eggs')
echo $files->read('notes/today.txt')      // 'Buy eggs' because the second write replaced the first
$files->write('settings.json', { theme: 'dark', size: 14 })
echo $files->read('settings.json')       // { theme: 'dark', size: 14 } because the map was written as JSON
```
