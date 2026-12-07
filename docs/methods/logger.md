# Logging

`$log` is every script's logger. A log entry has a level, a message, a category and fields, and providers decide where entries go: the terminal (the default, for `info` and above), a file, a function of yours, or memory. Levels from least to most serious are `trace`, `debug`, `info`, `warn`, `error` and `fatal`, and the settings' `logging.level` says which are written. [Logging: $log](../language.md#logging-log) shows how to set providers up.

The examples here keep their entries with a `memory` provider and read them back with [`->entries()`](#-entries), so you can see what each call logged. In an app, entries go wherever the settings send them.

## ->debug()

`->debug(message, fields?)` logs at `debug` level: detail that helps while you work on something, such as which cache key was missed, and that you don't want in production logs. Fields go in a map beside the message, so a log reader can search them:

```kscript
log_provider(type: 'memory', level: 'debug', replace)
$log->debug('Cache miss', { key: 'user:7' })
echo $log->entries()->first().level           // 'debug' because ->debug() logs at debug level
echo $log->entries()->first().fields.key      // 'user:7' because fields are kept beside the message
```

## ->entries()

`->entries()` gives what `memory` providers kept, oldest first, each as `{ time, level, category, message, fields, script, line }`. It is how a test checks that something was logged:

```kscript
log_provider(type: 'memory', replace)
$log->info('One')
$log->warn('Two')
echo $log->entries()->map(fn(entry) => "{ $entry.level }: { $entry.message }")   // ['info: One', 'warn: Two'] because both were kept, in order
```

## ->error()

`->error(message, fields?)` logs at `error` level: something failed and someone should look, such as a payment that was declined by the bank. Give a caught error as the fields to log its type and line too:

```kscript
log_provider(type: 'memory', replace)
$log->error('Payment failed', { order: 42 })
echo $log->entries()->first().level           // 'error' because ->error() logs at error level
echo $log->entries()->first().fields.order    // 42 because the order number was logged with it
```

## ->fatal()

`->fatal(message, fields?)` logs at `fatal` level, the most serious: the app can't carry on, such as when its database is gone. It only logs; stopping the script is up to you:

```kscript
log_provider(type: 'memory', replace)
$log->fatal('Database unreachable')
echo $log->entries()->first().level           // 'fatal' because ->fatal() logs at fatal level
```

## ->flush()

`->flush()` writes out entries that providers hold back, such as a file provider writing in batches or one that sends entries over the network. They are written when the script ends anyway; flush before something that may stop the process, or before reading a log file back:

```kscript
log_provider(type: 'memory', replace)
$log->info('Saved')
$log->flush()
echo $log->entries()->count()                 // 1 because the entry is kept, and flushing doesn't remove it
```

## ->info()

`->info(message, fields?)` logs at `info` level: the normal things an app does that are worth a line, such as an order placed or a job finished. `info` is the lowest level written unless the settings say otherwise:

```kscript
log_provider(type: 'memory', replace)
$log->info('Order placed', { order: 42, total: 30 })
echo $log->entries()->first().message         // 'Order placed' because that is the message logged
echo $log->entries()->first().fields.total    // 30 because the total was logged with it
```

## ->is_enabled()

`->is_enabled(level)` is true when entries at that level would be written somewhere. Check it before building a message that takes work, such as writing a big map as JSON, so the work is skipped when nothing would be logged:

```kscript
log_provider(type: 'memory', level: 'info', replace)
echo $log->is_enabled('debug')     // false because the lowest level kept is info
echo $log->is_enabled('error')     // true because error is above info
```

## ->log()

`->log(level, message, fields?)` logs at a level given by name. Use it when the level is worked out at run time, such as from a setting; otherwise the named methods read better:

```kscript
log_provider(type: 'memory', replace)
$attempt = 2
$log->log($attempt > 1 ? 'warn' : 'info', 'Retrying', { attempt: $attempt })
echo $log->entries()->first().level           // 'warn' because the second attempt logs as a warning
```

## ->named()

`->named(category)` gives a logger for a category, such as `payments` or `db`. The settings can set a level for each category (`logging.levels`), so one part of an app can log in more detail than the rest. A logger named inside a named logger joins the names, as `db.queries`:

```kscript
log_provider(type: 'memory', replace)
$log->named('payments')->info('Charged the card')
echo $log->entries()->first().category        // 'payments' because the entry came from the payments logger
```

## ->trace()

`->trace(message, fields?)` logs at `trace` level, the least serious: step-by-step detail you only want while chasing a problem. It is off unless the settings or a provider ask for `trace`:

```kscript
log_provider(type: 'memory', level: 'trace', replace)
$log->trace('Looking up the user', { id: 7 })
echo $log->entries()->first().level           // 'trace' because this provider keeps everything
```

## ->warn()

`->warn(message, fields?)` logs at `warn` level: something isn't right but the app carried on, such as a disk filling up or a retry that worked the second time:

```kscript
log_provider(type: 'memory', replace)
$log->warn('Disk is nearly full', { free: '2 GB' })
echo $log->entries()->first().level           // 'warn' because ->warn() logs at warn level
echo $log->entries()->first().fields.free     // '2 GB' because the free space was logged with it
```

## ->with()

`->with(fields)` gives a logger that adds these fields to everything it logs. Make one at the start of a request or a job, with its id, and every line it logs can be found together:

```kscript
log_provider(type: 'memory', replace)
$request_log = $log->with({ request: 'abc123' })
$request_log->info('Started')
$request_log->info('Handled')
echo $log->entries()->map(.fields.request)    // ['abc123', 'abc123'] because both entries carry the request id
```
