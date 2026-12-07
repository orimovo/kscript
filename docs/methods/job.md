# Jobs

A job is a piece of work to run later, away from the person waiting for a page, such as sending an email or resizing a photo. A `job` block from `KScript.Queue` declares one, with its fields and a `handle` function that does the work, and `Name(field: value)` makes one ready to run. [Queues and jobs](../queues.md) covers workers, retries and the drivers that keep queued jobs.

```kscript
import KScript.Queue

/// Resizes an uploaded photo to the sizes the gallery shows.
job ResizePhoto(queue: 'photos', tries: 3) {
  photo: string

  fn handle() {
    echo "Resized {.photo}"
  }
}
```

The examples declare their jobs in the same file to keep them short; in a project each job has a file of its own.

## ->dispatch()

`->dispatch(delay?, at?, queue?, connection?, after_commit?)` puts the job on a queue and returns at once, with what was queued: its `id`, `job`, `queue`, `connection` and `available_at`. `delay:` (such as `10m`) or `at:` (a date) make it wait, and `queue:` and `connection:` send it somewhere other than the job's own. The examples use `@fake_queue()`, which keeps dispatched jobs instead of running them, as a test does:

```kscript
import KScript.Queue

job ResizePhoto(queue: 'photos') {
  photo: string

  fn handle() {
    echo "Resized {.photo}"
  }
}

@fake_queue()
$queued = ResizePhoto(photo: 'beach.jpg')->dispatch()
echo $queued.queue        // 'photos' because that is the job's own queue
$later = ResizePhoto(photo: 'pier.jpg')->dispatch(delay: 10m, queue: 'low')
echo $later.queue         // 'low' because queue: sends this one somewhere else
echo $later.available_at > @now()     // true because delay: makes it wait ten minutes
```

## ->run()

`->run()` runs the job's `handle` here and now, with no queue and no retries, and gives what `handle` gives. Errors reach the caller. Use it in a script that runs on its own, or to try a job out while you write it:

```kscript
import KScript.Queue

job CountWords {
  text: string

  fn handle() {
    return .text->words()->count()
  }
}

echo CountWords(text: 'The quick brown fox')->run()      // 4 because handle ran at once and its value came back
```
