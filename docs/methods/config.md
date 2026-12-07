# Settings

`$config` holds the app's own settings: its name, its database, its cache, anything you put in the `config` section of `kscript.json`, an environment's `kscript.<env>.json` or `config.kscript`. Every script, page, route and test can read it without an import. A setting reads like a field, `$config.app.name`, and is `null` when it isn't set. [Settings: $config](../language.md#settings-config) shows where settings come from; the methods below read them by path, insist on the ones that must be there, and say where they came from.

The examples set their settings with `config(defaults: ...)` so they run on their own; in an app they come from the project's files.

## ->all()

`->all()` gives every setting as one map, with the files' layers already merged. Use it to see what an app is running with, or to hand the settings to something else as a whole:

```kscript
config(defaults: { server: { port: 8080 }, app: { name: 'Shop' } })
echo $config->all().server.port      // 8080 because the defaults set server.port
echo $config->all()->keys()          // ['server', 'app'] because those are the top-level settings
```

## ->environment()

`->environment()` gives the environment the settings were read for, such as `staging` or `production`, or `null` when none was chosen. Choose one with `kscript --env staging` or `KSCRIPT_ENV`. Use it to switch something on only in one place:

```kscript
config(env: 'staging')
echo $config->environment()                     // 'staging' because config(env:) chose it
echo $config->environment() == 'production'     // false because this is staging
```

## ->get()

`->get(path, default?)` reads a setting by its path, with dots between the names (`database.port`) and numbers for list items (`servers.0.name`), and gives `default` when it isn't set. It suits paths you build at run time, and settings that have a sensible fallback:

```kscript
config(defaults: { http: { timeout: 10 }, servers: [{ name: 'eu-1' }] })
echo $config->get('http.timeout', 30)      // 10 because the setting is there, so the default isn't used
echo $config->get('http.retries', 3)       // 3 because http.retries isn't set
echo $config->get('servers.0.name')        // 'eu-1' because 0 picks the first server
```

## ->has()

`->has(path)` is true when the setting is set. Use it to switch a feature on only when it has been configured, such as sending mail only when a mail server is set:

```kscript
config(defaults: { mail: { host: 'smtp.example.com' } })
echo $config->has('mail.host')         // true because the mail host is set
echo $config->has('payments.key')      // false because no payment key is set
```

## ->reload()

`->reload()` reads the settings files again and gives the new settings. A long-running app, such as a server, reads its settings once at the start; reload when a file has changed and you want the change without a restart:

```kscript
config(defaults: { server: { port: 8080 } })
echo $config->reload()->get('server.port', 80)   // 8080 because the same defaults are read again
```

## ->require()

`->require(path)` reads a setting that must be set, and stops with a clear message naming the setting when it isn't. Use it at the start of a script for things it can't work without, such as an API key, so the script fails straight away rather than halfway through:

```kscript
config(defaults: { app: { name: 'Shop' } })
echo $config->require('app.name')     // 'Shop' because the setting is there
```

## ->sources()

`->sources()` lists the files the settings came from, in the order they were read, each as `{ name, path, kind }`. When a setting has a value you didn't expect, this shows which file set it:

```kscript
config(defaults: { app: { name: 'Shop' } })
echo $config->sources()->map(.kind)     // ['defaults'] because these settings came from defaults, not from a file
```
