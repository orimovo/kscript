# App folders: KScript.Storage

## Introduction

Most apps keep a few files of their own: settings, saved data, a cache, recent files and logs. Each operating system has a place for each of these, and the places differ from macOS to Windows to Linux. KScript.Storage finds the right one for you. You name the kind of folder, and your script reads and writes files in it without building any paths.

To get started, import the package and ask for a folder with `@storage()`:

```kscript
import KScript.Storage

$settings = @storage(config)->read('settings.json', default: { theme: 'light' })
$settings.theme = 'dark'
@storage(config)->write('settings.json', $settings)
```

[`samples/storage`](../samples/storage) is a small notes app that keeps its notes, a counter and the person's own settings this way.

## The folders

`@storage(kind)` gives one of the app's folders. The kind is `data` when you leave it out:

| Kind | For | macOS | Windows | Linux |
| --- | --- | --- | --- | --- |
| `config` | Settings | `~/Library/Application Support/<App>` | `%APPDATA%\<App>` | `$XDG_CONFIG_HOME/<app>` (`~/.config/<app>`) |
| `data` | The app's own files | `~/Library/Application Support/<App>` | `%LOCALAPPDATA%\<App>` | `$XDG_DATA_HOME/<app>` (`~/.local/share/<app>`) |
| `cache` | Files that can be made again | `~/Library/Caches/<App>` | `%LOCALAPPDATA%\<App>\Cache` | `$XDG_CACHE_HOME/<app>` (`~/.cache/<app>`) |
| `state` | History, recent files, window positions | `~/Library/Application Support/<App>` | `%LOCALAPPDATA%\<App>\State` | `$XDG_STATE_HOME/<app>` (`~/.local/state/<app>`) |
| `logs` | Log files | `~/Library/Logs/<App>` | `%LOCALAPPDATA%\<App>\Logs` | `$XDG_STATE_HOME/<app>/logs` |

On Windows, settings go in the roaming `AppData` folder, so they follow the person to another computer, and everything else stays in `LocalAppData`. macOS keeps settings, data and state together in Application Support, as Mac apps do. On Linux, the folder name is lower case with dashes, so `Life Lab` becomes `life-lab`, and the `XDG_*` variables are used when they hold an absolute path.

A folder is created the first time something is written to it. Reading from an app that hasn't saved anything yet gives you the default, not an error.

`@app_folders()` gives every folder as a map, which is handy for a "show me where my files are" command:

```kscript
import KScript.Storage

for kind, folder in @app_folders() {
  echo "{ $kind }: { $folder }"
}
```

### Which app the folders belong to

The folders are named after the app. KScript.Storage finds the name in this order:

1. The `app` argument: `@storage(data, app: 'Notes')`.
2. `app.name` in the nearest `kscript.json`, then its `name` (see [Projects](projects.md)).
3. The script's file name without its extension, so `notes.kscript` is `notes`.

`@app_name()` tells you the name a script gets. Characters that can't be in a folder name, such as `/` and `:`, become dashes.

```kscript
// notes.kscript, in a folder with no kscript.json
import KScript.Storage

echo @app_name()                        // 'notes' because that is the script's file name
$data = @storage(data, app: 'Notes')    // the Notes app's data folder, whatever the script is called
```

## Reading and writing files

A folder has methods for the files in it. A file's name is its path inside the folder, with `/` between folders on every platform. A name that would leave the folder, such as `../other` or an absolute path, is refused.

```kscript
import KScript.Storage

$data = @storage(data)
$data->write('lists/shopping.txt', 'Milk')         // makes the lists folder too
$data->write('lists/shopping.txt', ', eggs', append)
echo $data->read('lists/shopping.txt')             // 'Milk, eggs' because append adds to the end
echo $data->exists('lists/shopping.txt')           // true because the file is there now
```

Reading `'../other.txt'` stops with a `Permission` error, because that name leaves the folder. [Storage folders](/reference/methods/storage) lists every method.

### Reading files

`->read()` reads a file in the format its extension names: `notes.txt` as text, `settings.json` as JSON, a `.yaml` or `.csv` file as data, and an image as its bytes. When the file isn't there, you get `null`, or the default you give:

```kscript
import KScript.Storage

$notes = @storage(data)->read('notes.txt', default: '')
echo $notes
```

`recent.json` is read as JSON, so the default is a list too. `->exists()` tells you whether a file or folder is there, and with no name, whether the folder itself exists yet:

```kscript
import KScript.Storage

$recent = @storage(state)->read('recent.json', default: [])
if not @storage(state)->exists('recent.json') => echo 'Nothing opened yet'
echo $recent
```

### Reading typed settings

Give `->read()` a type with `as:`, and it checks the file's shape and turns its objects into records of that type. A missing file gives you the default exactly as you wrote it, so make the default a record of the same type:

```kscript
import KScript.Storage

type Settings {
  theme: string
}

$settings = @storage(config)->read('settings.json', default: Settings({ theme: 'light' }), as: Settings)
echo $settings.theme
```

### Writing files

`->write()` writes text as it is, and a list or map in the format the extension names: indented JSON for `counter.json`. It writes beside the old file and then moves the new one into place, so a crash never leaves half a file. `append` adds text to the end of a file instead:

```kscript
import KScript.Storage

@storage(data)->write('notes/today.txt', 'Buy milk')
@storage(data)->write('counter.json', { count: 1 })
@storage(logs)->write('app.log', 'Started\n', append)
```

### Binary files, moving and copying

An image, a pdf or a zip file is read as a `base64` value of its bytes, and `as: bytes` reads any other file that way. `->write()` writes a `base64` value as its bytes. `->file()` gives a file in the folder as a [file value](language.md), with `.size`, `.modified`, `.mime` and the file methods. `->move()` and `->copy()` keep a file inside the folder, and `overwrite` replaces what is already there:

```kscript
import KScript.Storage

$data = @storage(data)
$data->write('avatars/ann.png', $upload.bytes)
echo "{ $data->file('avatars/ann.png').size } bytes"
$data->copy('avatars/ann.png', 'avatars/ann-original.png')
$data->move('avatars/ann.png', 'avatars/1.png', overwrite)
```

This is how a route keeps an [uploaded file](http.md#uploaded-files).

### Listing, deleting and clearing

`->list()` gives the names of the files, sorted, such as `['notes/a.txt', 'settings.json']`. Give it a wildcard such as `'*.json'` to list only some, and `recursive` to look inside folders too. `->delete()` deletes a file, or a folder and everything in it, and returns true if something was deleted. `->clear()` deletes everything in the folder and returns how many files there were:

```kscript
import KScript.Storage

echo @storage(data)->list(recursive)
@storage(cache)->delete('thumbnails')
echo "Cleared { @storage(cache)->clear() } files"
```

### Folders inside folders

`->folder()` gives a folder inside this one, with the same methods:

```kscript
import KScript.Storage

$drafts = @storage(data)->folder('drafts')
$drafts->write('letter.md', '# Dear Joan')
for name in $drafts->list('*.md') {
  echo "{ $name }: { $drafts->read($name)->count() } characters"
}
$drafts->delete('letter.md')
```

A folder also has the fields `.app`, `.kind` and `.path` (its own full path), and it prints as its path. When you need more than these methods, `->path_of()` gives a file's full path to pass to KScript.IO.

## The person's own settings

`$config` holds the project's settings, from the `config` section of `kscript.json` (see [Settings](language.md#settings-config)). With `"user_config": true` in the `app` section, it also reads `config.json` from the app's config folder, after the project's own settings:

```jsonc
// kscript.json
{
  "app": { "name": "Notes", "user_config": true },
  "config": { "greeting": "Hello" }
}
```

A person can then change a setting for themselves without editing the project, and a script can save one for them:

```kscript
import KScript.Storage

echo $config.greeting
@storage(config)->write('config.json', { greeting: 'Hi there' })
echo $config->reload().greeting
```

The `config` statement does the same for one script: `config(user)`.

## Buckets on S3 and MinIO

App folders are on the machine the app runs on. When the app runs on more than one machine, or in a container that is replaced on each deploy, keep uploads, reports and backups in a bucket instead. `@bucket()` gives one on an S3-compatible server: AWS S3, MinIO, Cloudflare R2, Backblaze B2, DigitalOcean Spaces and the like. A bucket has the methods a folder has, so moving from one to the other is a change of one line:

```kscript
import KScript.Storage

$files = @bucket()
$files->write('avatars/ann.png', $upload.bytes)
echo $files->exists('avatars/ann.png')                  // true because it was just written
echo $files->url('avatars/ann.png', expires: 1h)        // an address anyone can open for an hour
```

[Buckets](/reference/methods/bucket) lists every method, with examples.

### The settings

The server and the key to sign in with go in the `storage.s3` section of your config. For MinIO on your own machine:

```jsonc
// kscript.json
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

For AWS S3, leave out `endpoint` and give the region instead. Keep the key and secret out of the project: put them in the environment, where KScript finds them under the names the AWS tools use.

| Setting | Variable | What it is |
| --- | --- | --- |
| `endpoint` | `AWS_ENDPOINT_URL_S3`, `AWS_ENDPOINT_URL` | The server's address, such as `http://localhost:9000`. Leave it out for AWS S3 |
| `region` | `AWS_REGION`, `AWS_DEFAULT_REGION` | The bucket's region, such as `eu-west-2`. `us-east-1` when left out, which MinIO uses too |
| `key` | `AWS_ACCESS_KEY_ID` | The access key |
| `secret` | `AWS_SECRET_ACCESS_KEY` | Its secret |
| `token` | `AWS_SESSION_TOKEN` | A session token, for keys that only last a while |
| `bucket` | `AWS_BUCKET` | The bucket `@bucket()` gives when no name is passed |
| `path_style` | `AWS_USE_PATH_STYLE_ENDPOINT` | `true` reaches a bucket as `endpoint/bucket`, which MinIO needs. It is on when there is an `endpoint`, and off for AWS, which gives each bucket its own host name |
| `url` | `AWS_URL` | The address a CDN or public domain serves the bucket at, for `->url()` |

A setting in the config wins over its variable. With no key or secret anywhere, `@bucket()` stops with an error that says where they go.

### Choosing a bucket

`@bucket()` gives the bucket the settings name, and `@bucket('reports')` another bucket on the same server. A bucket has to be made before it is used. On your own MinIO, `create` makes it the first time, and does nothing once it is there:

```kscript
import KScript.Storage

$reports = @bucket('reports', create)
$reports->write('june.csv', $rows)
```

On AWS, make buckets with the AWS console or your infrastructure tools instead, so their access rules are set on purpose.

### A bucket beside the project

To run the S3 server yourself, add the `rustfs` provider to an [environment](environments.md). It runs [RustFS](https://rustfs.com), an open-source S3-compatible server, beside the project and fills in `storage.s3` for it, so `@bucket()` reaches it with no settings of your own. Make the bucket the first time with `@bucket(create)`. RustFS takes the place of MinIO, which no longer publishes images to run.

```sh
kscript provider add rustfs
```

```kscript
import KScript.Run

environment docker {
  fn build(setup: Setup) => $setup
    ->run(in: Docker, as: site, port: 8080)
    ->provide([RustFS(bucket: 'photos', secret: @env('S3_SECRET'))])
}
```

`kscript make docker` and `kscript make deploy` add it for you when `storage.s3` points at the project's own machine (an endpoint on `localhost`). When it points anywhere else, they leave the bucket where it is, and a deploy reads its key and secret from `AWS_ACCESS_KEY_ID` and `AWS_SECRET_ACCESS_KEY`.

## Where storage works

You may use KScript.Storage in scripts, desktop apps and the controllers of `kscript serve`. In a controller, the app's folders are the one place outside the site folder it can write to. Pages are read-only, so they can read from storage but not write.

The docs' "try it" boxes don't run KScript.Storage, because it writes outside the example's own folder.

### Moving the folders

Two environment variables move the folders, which tests, portable installs and containers use:

- [`KSCRIPT_STORAGE_ROOT`](/reference/environment#env-kscript-storage-root) moves every app's folders to `<root>/<app>/<kind>`, such as `<root>/notes/data`.
- [`KSCRIPT_PROJECT_DATA_ROOT`](/reference/environment#env-kscript-project-data-root) is the folder for relative auth and SQLite paths in `kscript.json`, instead of the project folder. A path that leaves it is an error.

Both need an absolute path.

```sh
KSCRIPT_STORAGE_ROOT=/tmp/notes-test kscript test   # the tests' files go to /tmp/notes-test/<app>/data and the like
```

In Docker, put both on a volume, or users, sessions and stored files are lost when the container is recreated. The Docker provider `kscript make docker` sets up does this for you (see [Where a container keeps its data](projects.md#where-a-container-keeps-its-data)).

KScript.Cache keeps its file cache in the `cache` folder (see [Caching](cache.md)).
