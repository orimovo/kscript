# Queues

A queue holds jobs waiting for a worker, and the jobs that failed for good so you can see why. `@queue(name?, connection?)` from `KScript.Queue` gives one, by default the default queue of the default connection. Its methods do what `kscript queue` does at the command line, from a script, such as an admin page that shows what is waiting and retries what failed. [Managing queues](../queues.md#managing-queues) covers the command.

The examples use the `memory` connection, which keeps jobs for as long as the script runs, and this job:

```kscript file=jobs/resize-photo.kscript
import KScript.Queue

job ResizePhoto(queue: 'photos', connection: 'memory') {
  photo: string

  fn handle() {
    echo "Resized {.photo}"
  }
}
```

A job only fails for good inside a worker, after its tries, so the examples' queues have no failed jobs. Each failed job has an `id`, the `job`'s name, its `fields`, `attempts`, `failed_at` and the `error`.

## ->batch()

`->batch(id)` gives a [batch](batch.md) dispatched on this connection as the queue has it now, or `null` when there is none with that id. Use it on a page that shows how far a long import has got:

```kscript
import KScript.Queue
import "jobs/resize-photo.kscript"

$batch = @batch([ResizePhoto(photo: 'beach.jpg'), ResizePhoto(photo: 'pier.jpg')])->dispatch()
$now = @queue('photos', connection: 'memory')->batch($batch.id)
echo $now.total                                               // 2 because the batch has two photos
echo $now.pending                                             // 2 because no worker has run them yet
echo @queue(connection: 'memory')->batch('no-such-batch')     // null because no batch has that id
```

## ->clear()

`->clear(failed?)` removes every waiting job and gives how many there were, as `kscript queue clear` does. With `failed`, it deletes the queue's failed jobs instead, as `kscript queue delete --all` does. Use it to drop work that is no longer wanted, such as photos for an album that was deleted:

```kscript
import KScript.Queue
import "jobs/resize-photo.kscript"

ResizePhoto(photo: 'beach.jpg')->dispatch()
ResizePhoto(photo: 'pier.jpg')->dispatch()
$photos = @queue('photos', connection: 'memory')
echo $photos->clear()             // 2 because two jobs were waiting
echo $photos->size()              // 0 because both were removed
echo $photos->clear(failed)       // 0 because no job has failed
```

## ->failed()

`->failed()` gives the queue's jobs that failed for good, each with its `id`, `job`, `fields`, `attempts`, `failed_at` and `error`. Show them on an admin page, then [`->retry()`](#-retry) or [`->remove()`](#-remove) each one:

```kscript
import KScript.Queue

$photos = @queue('photos', connection: 'memory')
for job in $photos->failed() {
  echo "{ $job.job } { $job.id }: { $job.error.message }"
}
echo $photos->failed()        // [] because no photo job has failed
```

## ->remove()

`->remove(id)` deletes a failed job for good, as `kscript queue delete` does, and is true when there was one with that id. Use it for a job that should never be tried again, such as one for a photo that was deleted:

```kscript
import KScript.Queue

$photos = @queue('photos', connection: 'memory')
echo $photos->remove('20261207-1042')     // false because no failed job has that id
```

## ->retry()

`->retry(id?, all?)` puts a failed job back on its queue with its tries reset, and is true when there was one with that id. With `all`, it puts back every failed job of the queue, as `kscript queue retry --all` does. Use it once you have fixed what made them fail, such as a mail server that was down:

```kscript
import KScript.Queue

$photos = @queue('photos', connection: 'memory')
echo $photos->retry('20261207-1042')      // false because no failed job has that id
echo $photos->retry(all)                  // false because there were no failed jobs to put back
```

## ->size()

`->size()` gives how many jobs are waiting, including ones delayed until later. Use it to watch a queue that may be falling behind, such as warning when more than 1000 emails are waiting:

```kscript
import KScript.Queue
import "jobs/resize-photo.kscript"

ResizePhoto(photo: 'beach.jpg')->dispatch()
ResizePhoto(photo: 'pier.jpg')->dispatch(delay: 1h)
echo @queue('photos', connection: 'memory')->size()       // 2 because a delayed job counts as waiting too
```

## ->waiting()

`->waiting()` gives the waiting jobs, oldest first, each with its `id`, `job`, `queue`, `fields`, `attempts` and `available_at`. Use it to list what is still to do, as `kscript queue list` does:

```kscript
import KScript.Queue
import "jobs/resize-photo.kscript"

ResizePhoto(photo: 'beach.jpg')->dispatch()
ResizePhoto(photo: 'pier.jpg')->dispatch()
$waiting = @queue('photos', connection: 'memory')->waiting()
echo $waiting->map(.fields.photo)     // ['beach.jpg', 'pier.jpg'] because both are waiting, oldest first
echo $waiting->first().attempts       // 0 because no worker has tried it yet
```
